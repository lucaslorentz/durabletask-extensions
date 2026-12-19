using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace LLL.DurableTask.Tests.Worker;

// The same rewrite tests on the databases, where the stored events are really updated

[Collection("Postgres")]
public class PostgresDTFxRewriteHistoryTests : DTFxRewriteHistoryTests
{
    public PostgresDTFxRewriteHistoryTests(ITestOutputHelper output) : base(output) { }

    protected override void ConfigureStorage(IServiceCollection services)
    {
        var connectionString = Configuration.GetConnectionString("Postgres");
        Skip.If(string.IsNullOrWhiteSpace(connectionString), "Postgres connection string not configured");
        services.AddDurableTaskEFCoreStorage().UseNpgsql(connectionString);
    }
}

[Collection("Postgres")]
public class PostgresClientRewriteHistoryTests : ClientRewriteHistoryTests
{
    public PostgresClientRewriteHistoryTests(ITestOutputHelper output) : base(output) { }

    protected override void ConfigureStorage(IServiceCollection services)
    {
        var connectionString = Configuration.GetConnectionString("Postgres");
        Skip.If(string.IsNullOrWhiteSpace(connectionString), "Postgres connection string not configured");
        services.AddDurableTaskEFCoreStorage().UseNpgsql(connectionString);
    }
}

[Collection("MySql")]
public class MySqlDTFxRewriteHistoryTests : DTFxRewriteHistoryTests
{
    public MySqlDTFxRewriteHistoryTests(ITestOutputHelper output) : base(output) { }

    protected override void ConfigureStorage(IServiceCollection services)
    {
        var connectionString = Configuration.GetConnectionString("MySql");
        Skip.If(string.IsNullOrWhiteSpace(connectionString), "MySql connection string not configured");
        services.AddDurableTaskEFCoreStorage().UseMySql(connectionString, MySqlServerVersion.AutoDetect(connectionString));
    }
}

[Collection("MySql")]
public class MySqlClientRewriteHistoryTests : ClientRewriteHistoryTests
{
    public MySqlClientRewriteHistoryTests(ITestOutputHelper output) : base(output) { }

    protected override void ConfigureStorage(IServiceCollection services)
    {
        var connectionString = Configuration.GetConnectionString("MySql");
        Skip.If(string.IsNullOrWhiteSpace(connectionString), "MySql connection string not configured");
        services.AddDurableTaskEFCoreStorage().UseMySql(connectionString, MySqlServerVersion.AutoDetect(connectionString));
    }
}

[Collection("SqlServer")]
public class SqlServerDTFxRewriteHistoryTests : DTFxRewriteHistoryTests
{
    public SqlServerDTFxRewriteHistoryTests(ITestOutputHelper output) : base(output) { }

    protected override void ConfigureStorage(IServiceCollection services)
    {
        var connectionString = Configuration.GetConnectionString("SqlServer");
        Skip.If(string.IsNullOrWhiteSpace(connectionString), "SqlServer connection string not configured");
        services.AddDurableTaskEFCoreStorage().UseSqlServer(connectionString);
    }
}

[Collection("SqlServer")]
public class SqlServerClientRewriteHistoryTests : ClientRewriteHistoryTests
{
    public SqlServerClientRewriteHistoryTests(ITestOutputHelper output) : base(output) { }

    protected override void ConfigureStorage(IServiceCollection services)
    {
        var connectionString = Configuration.GetConnectionString("SqlServer");
        Skip.If(string.IsNullOrWhiteSpace(connectionString), "SqlServer connection string not configured");
        services.AddDurableTaskEFCoreStorage().UseSqlServer(connectionString);
    }
}
