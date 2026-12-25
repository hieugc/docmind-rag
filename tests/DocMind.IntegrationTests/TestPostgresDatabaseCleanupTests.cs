using Npgsql;

namespace DocMind.IntegrationTests;

public sealed class TestPostgresDatabaseCleanupTests
{
    [PostgresFact]
    public void Create_AssignsCurrentProcessScopedCloneName()
    {
        using var db = TestPostgresDatabase.Create();
        var databaseName = new NpgsqlConnectionStringBuilder(db.ConnectionString).Database;

        Assert.NotNull(databaseName);
        Assert.StartsWith($"docmind_t_{Environment.ProcessId}_", databaseName, StringComparison.Ordinal);
        Assert.True(databaseName.Length <= 63, $"PostgreSQL identifier exceeded 63 chars: {databaseName.Length}");
    }

    [Theory]
    [InlineData("docmind_tpl_12345_abc", true, 12345)]
    [InlineData("docmind_t_98765_abc", true, 98765)]
    [InlineData("docmind", false, 0)]
    [InlineData("postgres", false, 0)]
    [InlineData("docmind_tree_abc", false, 0)]
    [InlineData("docmind_tpl_notapid_abc", false, 0)]
    public void TryGetOwnerPid_ParsesValidTestDatabasePrefixesOnly(string name, bool expectedMatch, int expectedPid)
    {
        var matched = TestPostgresDatabase.TryGetOwnerPid(name, out var pid);

        Assert.Equal(expectedMatch, matched);
        Assert.Equal(expectedPid, pid);
    }

    [PostgresFact]
    public void PruneStaleDatabases_DropsDeadPidTestDatabases_AndPreservesLivePidAndPrimaryDatabases()
    {
        var raw = Environment.GetEnvironmentVariable("DOCMIND_TEST_POSTGRES")!;
        var deadTpl = $"docmind_tpl_999999_{Guid.NewGuid():N}";
        var deadClone = $"docmind_t_999999_{Guid.NewGuid():N}";
        var liveTpl = $"docmind_tpl_{Environment.ProcessId}_{Guid.NewGuid():N}";

        var adminBuilder = new NpgsqlConnectionStringBuilder(raw) { Pooling = false };
        try
        {
            using (var admin = new NpgsqlConnection(adminBuilder.ConnectionString))
            {
                admin.Open();
                foreach (var dbName in new[] { deadTpl, deadClone, liveTpl })
                {
                    using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{dbName}\"", admin);
                    cmd.ExecuteNonQuery();
                }
            }

            var pruned = TestPostgresDatabase.PruneStaleDatabases(raw);
            Assert.True(pruned >= 2);

            using (var admin = new NpgsqlConnection(adminBuilder.ConnectionString))
            {
                admin.Open();
                var remaining = new HashSet<string>(StringComparer.Ordinal);
                using var list = new NpgsqlCommand("SELECT datname FROM pg_database WHERE NOT datistemplate;", admin);
                using var reader = list.ExecuteReader();
                while (reader.Read()) remaining.Add(reader.GetString(0));

                Assert.DoesNotContain(deadTpl, remaining);
                Assert.DoesNotContain(deadClone, remaining);
                Assert.Contains(liveTpl, remaining);
                Assert.Contains("docmind", remaining);
            }
        }
        finally
        {
            using var admin = new NpgsqlConnection(adminBuilder.ConnectionString);
            admin.Open();
            foreach (var dbName in new[] { deadTpl, deadClone, liveTpl })
            {
                using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{dbName}\" WITH (FORCE)", admin);
                drop.ExecuteNonQuery();
            }
        }
    }
}
