using Microsoft.EntityFrameworkCore;

namespace LicensingWorkflow.Api.Data;

internal static class ImportSchema
{
    // EnsureCreated covers new databases. Upgrade databases created before batch import in place.
    public static void Upgrade(AppDbContext db)
    {
        db.Database.CreateExecutionStrategy().Execute(() =>
        {
            using var transaction = db.Database.BeginTransaction();
            if (db.Database.IsSqlServer())
            {
                db.Database.ExecuteSqlRaw("""
                    DECLARE @lockResult int;
                    EXEC @lockResult = sys.sp_getapplock
                        @Resource = N'LicensingWorkflow.ImportSchema',
                        @LockMode = 'Exclusive',
                        @LockOwner = 'Transaction',
                        @LockTimeout = 10000;
                    IF @lockResult < 0
                        THROW 51000, 'Could not acquire the import schema upgrade lock.', 1;

                    IF COL_LENGTH(N'dbo.Applications', N'LegacyId') IS NULL
                    BEGIN
                        ALTER TABLE dbo.Applications ADD LegacyId nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL,
                            LegacyUpdatedAt datetimeoffset NULL;
                        EXEC(N'CREATE UNIQUE INDEX IX_Applications_LegacyId ON dbo.Applications (LegacyId) WHERE LegacyId IS NOT NULL');
                        CREATE TABLE dbo.ImportRuns (
                            Id uniqueidentifier NOT NULL PRIMARY KEY,
                            FileName nvarchar(255) NOT NULL,
                            Sha256 nvarchar(64) NOT NULL,
                            StartedAt datetimeoffset NOT NULL,
                            EndedAt datetimeoffset NOT NULL,
                            RowsRead int NOT NULL,
                            Inserted int NOT NULL,
                            Updated int NOT NULL,
                            Skipped int NOT NULL,
                            Rejected int NOT NULL
                        );
                        CREATE UNIQUE INDEX IX_ImportRuns_Sha256 ON dbo.ImportRuns (Sha256);
                    END
                    """);
            }
            else if (db.Database.SqlQueryRaw<int>("""
                SELECT COUNT(*) AS Value FROM pragma_table_info('Applications') WHERE name = 'LegacyId'
                """).Single() == 0)
            {
                db.Database.ExecuteSqlRaw("""
                    ALTER TABLE Applications ADD COLUMN LegacyId TEXT NULL;
                    ALTER TABLE Applications ADD COLUMN LegacyUpdatedAt TEXT NULL;
                    CREATE UNIQUE INDEX IX_Applications_LegacyId ON Applications (LegacyId);
                    CREATE TABLE ImportRuns (
                        Id TEXT NOT NULL PRIMARY KEY,
                        FileName TEXT NOT NULL,
                        Sha256 TEXT NOT NULL,
                        StartedAt TEXT NOT NULL,
                        EndedAt TEXT NOT NULL,
                        RowsRead INTEGER NOT NULL,
                        Inserted INTEGER NOT NULL,
                        Updated INTEGER NOT NULL,
                        Skipped INTEGER NOT NULL,
                        Rejected INTEGER NOT NULL
                    );
                    CREATE UNIQUE INDEX IX_ImportRuns_Sha256 ON ImportRuns (Sha256);
                    """);
            }

            transaction.Commit();
        });
    }
}
