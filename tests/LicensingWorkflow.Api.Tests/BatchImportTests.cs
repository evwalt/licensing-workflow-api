using System.Security.Cryptography;
using LicensingWorkflow.Api.Data;
using LicensingWorkflow.Api.Domain;
using LicensingWorkflow.Api.Import;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace LicensingWorkflow.Api.Tests;

public class BatchImportTests : IDisposable
{
    private const string Header =
        "ROW_ID,CREATED,LAST_UPD,CON_LAST_NAME,CON_FST_NAME,CON_EMAIL_ADDR,X_CREDENTIAL_TYPE,STATUS_CD,X_SUBMIT_DT";
    private readonly ApiFactory _factory = new();
    private readonly string _inbox = Path.Combine(Path.GetTempPath(), $"legacy-import-{Guid.NewGuid():N}");

    public BatchImportTests() => Directory.CreateDirectory(_inbox);

    public void Dispose()
    {
        _factory.Dispose();
        Directory.Delete(_inbox, recursive: true);
    }

    [Fact]
    public async Task Imports_applications_and_archives_the_file_with_a_run_record()
    {
        var input = Write("applications.csv",
            Row("1-A", lastName: "\"Rivera, Jr.\"", email: "ALEX@example.com"),
            Row("1-B", status: "In Review", updated: "12/06/2026 01:00:00"),
            Row("1-C", status: "Approved"),
            Row("1-D", status: "Denied"));
        var original = File.ReadAllBytes(input);
        var hash = Convert.ToHexString(SHA256.HashData(original));

        Assert.Equal(0, await RunAsync());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var applications = await db.Applications.OrderBy(a => a.LegacyId).ToListAsync();
        var first = applications[0];
        Assert.Equal("1-A", first.LegacyId);
        Assert.Equal("legacy:alex@example.com", first.ApplicantId);
        Assert.Equal("Alex Rivera, Jr.", first.ApplicantName);
        Assert.Equal("Contractor", first.LicenseType);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero), first.CreatedAt);
        Assert.Equal(new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero), first.SubmittedAt);
        Assert.Equal(new DateTimeOffset(2026, 12, 6, 1, 0, 0, TimeSpan.Zero), applications[1].LegacyUpdatedAt);
        Assert.Equal([ApplicationStatus.Submitted, ApplicationStatus.UnderReview,
            ApplicationStatus.Approved, ApplicationStatus.Denied], applications.Select(a => a.Status));
        Assert.Null(applications[2].DecidedAt);

        var run = await db.ImportRuns.SingleAsync();
        Assert.NotEqual(Guid.Empty, run.Id);
        Assert.Equal("applications.csv", run.FileName);
        Assert.Equal(hash, run.Sha256);
        Assert.True(run.StartedAt <= run.EndedAt);
        Assert.Equal((4, 4, 0, 0, 0), Counts(run));
        var history = await db.StatusChanges.ToDictionaryAsync(change => change.LicenseApplicationId);
        Assert.Equal(applications.Count, history.Count);
        Assert.All(applications, application =>
        {
            var change = history[application.Id];
            Assert.Equal(ApplicationStatus.Draft, change.From);
            Assert.Equal(application.Status, change.To);
            Assert.Equal($"import:{run.Id}", change.ChangedBy);
            Assert.Contains(run.FileName, change.Note);
        });
        Assert.Equal(original, File.ReadAllBytes(Archived(run)));
        Assert.False(File.Exists(input));
        Assert.False(File.Exists(Claimed(input)));
        Assert.False(File.Exists(Archived(run) + ".rejects.csv"));
    }

    [Fact]
    public async Task Writes_original_rejected_rows_and_reasons_and_imports_later_good_rows()
    {
        var invalidEmail = Row("1-B", lastName: "\"Rivera, Jr.\"", email: "invalid");
        var brokenQuote = "\"unterminated";
        Write("mixed.csv", Row("1-A"), invalidEmail, brokenQuote, Row("1-C"));

        Assert.Equal(0, await RunAsync());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var run = await db.ImportRuns.SingleAsync();
        Assert.Equal((4, 2, 0, 0, 2), Counts(run));
        Assert.Equal(["1-A", "1-C"], await db.Applications.OrderBy(a => a.LegacyId).Select(a => a.LegacyId).ToListAsync());
        var sidecar = Archived(run) + ".rejects.csv";
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(sidecar));
        using var rejects = new Microsoft.VisualBasic.FileIO.TextFieldParser(sidecar)
        {
            Delimiters = [","],
        };
        Assert.Equal(["OriginalRow", "Reason"], rejects.ReadFields()!);
        Assert.Equal([invalidEmail, "CON_EMAIL_ADDR must be an email address of at most 193 characters."], rejects.ReadFields()!);
        Assert.Equal([brokenQuote, "Expected nine CSV fields on one line."], rejects.ReadFields()!);
        Assert.True(rejects.EndOfData);
    }

    [Theory]
    [InlineData("", "2026-12-06T00:00:00Z", "Pending", "ROW_ID is required.")]
    [InlineData("1-A", "12/35/2026 13:00:00", "Pending", "Invalid LAST_UPD date.")]
    [InlineData("1-A", "2026-12-06T00:00:00Z", "Open", "Unknown STATUS_CD.")]
    public async Task Rejects_missing_fields_invalid_dates_and_unknown_statuses(
        string key, string updated, string status, string reason)
    {
        Write("bad.csv", Row(key, updated, status));

        Assert.Equal(0, await RunAsync());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var run = await db.ImportRuns.SingleAsync();
        Assert.Equal((1, 0, 0, 0, 1), Counts(run));
        Assert.EndsWith($",\"{reason}\"", File.ReadAllLines(Archived(run) + ".rejects.csv")[1]);
        Assert.False(await db.Applications.AnyAsync());
    }

    [Fact]
    public async Task Skips_the_same_file_hash_even_under_a_different_name()
    {
        Write("first.csv", Row("1-A"), Row("1-B", email: "invalid"));
        Assert.Equal(0, await RunAsync());
        var duplicate = Write("renamed.csv", Row("1-A"), Row("1-B", email: "invalid"));
        Assert.Equal(0, await RunAsync());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var run = await db.ImportRuns.SingleAsync();
        Assert.Equal("first.csv", run.FileName);
        Assert.Equal(1, await db.Applications.CountAsync());
        Assert.False(File.Exists(duplicate));
        var duplicateArchive = Path.Combine(_inbox, "archive", run.Sha256, "renamed.csv");
        Assert.True(File.Exists(duplicateArchive));
        Assert.Equal(File.ReadAllLines(Archived(run) + ".rejects.csv"), File.ReadAllLines(duplicateArchive + ".rejects.csv"));
    }

    [Theory]
    [InlineData("2026-12-06T01:00:00Z", true)]
    [InlineData("2026-12-05T23:00:00Z", false)]
    [InlineData("2026-12-06T01:00:00+01:00", false)]
    public async Task Replaces_a_row_only_when_last_upd_is_newer(string updated, bool shouldUpdate)
    {
        Write("applications.csv", Row("1-A"));
        Assert.Equal(0, await RunAsync());

        // A second export can have the same name but different content.
        Write("applications.csv", Row("1-A", updated, "In Review", "Reyes"));
        Assert.Equal(0, await RunAsync());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var application = await db.Applications.SingleAsync();
        Assert.Equal(shouldUpdate ? "Alex Reyes" : "Alex Rivera", application.ApplicantName);
        Assert.Equal(shouldUpdate ? ApplicationStatus.UnderReview : ApplicationStatus.Submitted, application.Status);
        var runs = await db.ImportRuns.ToListAsync();
        Assert.Equal(2, runs.Count);
        var second = Assert.Single(runs, r => r.Inserted == 0);
        Assert.Equal(shouldUpdate ? (1, 0, 1, 0, 0) : (1, 0, 0, 1, 0), Counts(second));
        Assert.All(runs, r => Assert.True(File.Exists(Archived(r))));
    }

    [Fact]
    public async Task Rejects_an_applicant_change_and_recovers_the_reject_when_archiving_is_retried()
    {
        Write("original.csv", Row("1-A"));
        Assert.Equal(0, await RunAsync());

        var changedOwner = Row("1-A", "2026-12-06T01:00:00Z", "Approved", "Reyes", "other@example.com");
        var olderChangedOwner = Row("1-A", "2026-12-05T23:00:00Z", email: "old@example.com");
        var input = Write("changed-owner.csv", changedOwner, olderChangedOwner);
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(input)));
        var sidecar = Path.Combine(_inbox, "archive", hash, "changed-owner.csv.rejects.csv");
        Directory.CreateDirectory(sidecar);
        Assert.Equal(1, await RunAsync());
        Assert.True(File.Exists(Claimed(input)));

        Directory.Delete(sidecar);
        Assert.Equal(0, await RunAsync());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var application = await db.Applications.SingleAsync();
        Assert.Equal("legacy:alex@example.com", application.ApplicantId);
        Assert.Equal("Alex Rivera", application.ApplicantName);
        Assert.Equal(ApplicationStatus.Submitted, application.Status);
        Assert.Single(await db.StatusChanges.ToListAsync());
        var run = await db.ImportRuns.SingleAsync(r => r.FileName == "changed-owner.csv");
        Assert.Equal((2, 0, 0, 0, 2), Counts(run));
        Assert.False(File.Exists(Claimed(input)));
        Assert.True(File.Exists(Archived(run)));
        const string reason = "applicant changed for an existing legacy record; needs manual review";
        Assert.Equal(["OriginalRow,Reason", $"\"{changedOwner}\",\"{reason}\"",
            $"\"{olderChangedOwner}\",\"{reason}\""], File.ReadAllLines(sidecar));
    }

    [Fact]
    public async Task Audits_status_changes_and_omits_updates_that_keep_the_same_status()
    {
        Write("original.csv", Row("1-A"));
        Assert.Equal(0, await RunAsync());
        Write("review.csv", Row("1-A", "2026-12-06T01:00:00Z", "In Review"));
        Assert.Equal(0, await RunAsync());
        Write("same-status.csv", Row("1-A", "2026-12-06T02:00:00Z", "In Review", "Reyes"));
        Assert.Equal(0, await RunAsync());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var application = await db.Applications.Include(a => a.History).SingleAsync();
        var run = await db.ImportRuns.SingleAsync(r => r.FileName == "review.csv");
        Assert.Equal("Alex Reyes", application.ApplicantName);
        Assert.Equal(2, application.History.Count);
        var change = Assert.Single(application.History, h => h.To == ApplicationStatus.UnderReview);
        Assert.Equal(ApplicationStatus.Submitted, change.From);
        Assert.Equal($"import:{run.Id}", change.ChangedBy);
        Assert.Contains(run.FileName, change.Note);
        Assert.InRange(change.ChangedAt, run.StartedAt, run.EndedAt);
    }

    [Fact]
    public async Task Mid_file_database_failure_rolls_back_prior_rows_and_allows_retry()
    {
        var input = Write("will-retry.csv", Row("1-A"), Row("fail"), Row("1-C", email: "invalid"));
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (db.Database.IsSqlServer())
        {
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE Applications ADD CONSTRAINT CK_FailImport CHECK (LegacyId <> 'fail')
                """);
        }
        else
        {
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER FailImport BEFORE INSERT ON Applications
                WHEN NEW.LegacyId = 'fail'
                BEGIN
                    SELECT RAISE(ABORT, 'Injected import failure');
                END;
                """);
        }

        Assert.Equal(1, await RunAsync());
        Assert.False(await db.Applications.AnyAsync());
        Assert.False(await db.StatusChanges.AnyAsync());
        Assert.False(await db.ImportRuns.AnyAsync());
        Assert.False(File.Exists(input));
        Assert.True(File.Exists(Claimed(input)));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_inbox, "archive"), "*", SearchOption.AllDirectories));

        if (db.Database.IsSqlServer())
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE Applications DROP CONSTRAINT CK_FailImport");
        else
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER FailImport");

        Assert.Equal(0, await RunAsync());
        Assert.Equal(2, await db.Applications.CountAsync());
        Assert.Equal((3, 2, 0, 0, 1), Counts(await db.ImportRuns.SingleAsync()));
        Assert.False(File.Exists(Claimed(input)));
    }

    [Fact]
    public async Task Retries_archiving_without_loading_the_file_again()
    {
        var input = Write("mixed.csv", Row("1-A"), Row("1-B", email: "invalid"));
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(input)));
        var blockedSidecar = Path.Combine(_inbox, "archive", hash, "mixed.csv.rejects.csv");
        Directory.CreateDirectory(blockedSidecar);

        Assert.Equal(1, await RunAsync());
        Assert.False(File.Exists(input));
        Assert.True(File.Exists(Claimed(input)));
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var originalRun = await db.ImportRuns.AsNoTracking().SingleAsync();

        Directory.Delete(blockedSidecar);
        Assert.Equal(0, await RunAsync());
        Assert.False(File.Exists(Claimed(input)));
        Assert.True(File.Exists(Archived(originalRun)));
        Assert.True(File.Exists(blockedSidecar));
        Assert.Equal(originalRun.Id, (await db.ImportRuns.AsNoTracking().SingleAsync()).Id);
        Assert.Equal(1, await db.Applications.CountAsync());
    }

    [Fact]
    public async Task Startup_adds_import_schema_to_an_existing_database_and_preserves_applications()
    {
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Applications.Add(new LicenseApplication
            {
                ApplicantId = "existing-owner",
                ApplicantName = "Existing Applicant",
                LicenseType = "Contractor",
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
            if (db.Database.IsSqlServer())
                await db.Database.ExecuteSqlRawAsync("DROP INDEX IX_Applications_LegacyId ON Applications");
            else
                await db.Database.ExecuteSqlRawAsync("DROP INDEX IX_Applications_LegacyId");
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE Applications DROP COLUMN LegacyId;
                ALTER TABLE Applications DROP COLUMN LegacyUpdatedAt;
                DROP TABLE ImportRuns;
                """);
        }

        using var restarted = _factory.WithWebHostBuilder(_ => { });
        using var restartedScope = restarted.Services.CreateScope();
        var upgraded = restartedScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var application = await upgraded.Applications.SingleAsync();
        Assert.Equal("existing-owner", application.ApplicantId);
        Assert.Null(application.LegacyId);
        Assert.Null(application.LegacyUpdatedAt);
        Assert.False(await upgraded.ImportRuns.AnyAsync());
    }

    private async Task<int> RunAsync()
    {
        using var configuration = new ConfigurationManager { ["Import:InboxPath"] = _inbox };
        var importer = ActivatorUtilities.CreateInstance<BatchImporter>(_factory.Services, configuration);
        return await importer.RunOnceAsync(CancellationToken.None);
    }

    private string Archived(ImportRun run) => Path.Combine(_inbox, "archive", run.Sha256, run.FileName);

    private string Claimed(string path) => Path.Combine(_inbox, "processing", Path.GetFileName(path));

    private string Write(string fileName, params string[] rows)
    {
        var path = Path.Combine(_inbox, fileName);
        File.WriteAllLines(path, rows.Prepend(Header));
        return path;
    }

    private static (int, int, int, int, int) Counts(ImportRun run) =>
        (run.RowsRead, run.Inserted, run.Updated, run.Skipped, run.Rejected);

    private static string Row(string key, string updated = "2026-12-06T00:00:00Z",
        string status = "Pending", string lastName = "Rivera", string email = "alex@example.com") =>
        $"{key},2026-12-01T09:00:00Z,{updated},{lastName},Alex,{email},Contractor,{status},2026-12-02T10:00:00Z";
}
