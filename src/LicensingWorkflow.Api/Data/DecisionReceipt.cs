using LicensingWorkflow.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace LicensingWorkflow.Api.Data;

internal sealed class DecisionReceipt
{
    public int ApplicationId { get; init; }
    public required string RequestKey { get; init; }
    public ApplicationStatus ToStatus { get; init; }
    public string? Note { get; init; }
    public required string Response { get; init; }

    internal static void Upgrade(AppDbContext db)
    {
        if (db.Database.IsSqlServer())
        {
            using var reader = new StreamReader(typeof(DecisionReceipt).Assembly
                .GetManifestResourceStream("LicensingWorkflow.Api.Migrations.001-add-decision-receipts.sql")!);
            var sql = reader.ReadToEnd();
            db.Database.CreateExecutionStrategy().Execute(() => db.Database.ExecuteSqlRaw(sql));
        }
        else
        {
            db.Database.ExecuteSqlRaw("""
                CREATE TABLE IF NOT EXISTS DecisionReceipts (
                    ApplicationId INTEGER NOT NULL REFERENCES Applications(Id) ON DELETE CASCADE,
                    RequestKey TEXT NOT NULL,
                    ToStatus TEXT NOT NULL,
                    Note TEXT NULL,
                    Response TEXT NOT NULL,
                    PRIMARY KEY (ApplicationId, RequestKey)
                )
                """);
        }
    }
}
