namespace LicensingWorkflow.Api.Tests;

/// <summary>A test that needs SQL Server (T-SQL views and stored procedures). Skipped unless TEST_SQLSERVER is set.</summary>
public sealed class SqlServerFactAttribute : FactAttribute
{
    public SqlServerFactAttribute()
    {
        if (!ApiFactory.UsesSqlServer)
            Skip = "Set TEST_SQLSERVER to run SQL Server tests.";
    }
}
