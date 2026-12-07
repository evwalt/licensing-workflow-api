using System.Data;
using System.Security.Cryptography;
using LicensingWorkflow.Api.Data;
using LicensingWorkflow.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace LicensingWorkflow.Api.Import;

public sealed class BatchImporter(
    IServiceScopeFactory scopes, IConfiguration configuration, TimeProvider clock, ILogger<BatchImporter> logger)
{
    // A nonzero exit code lets an external scheduler detect failures, while other files still get a turn.
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        var configuredInbox = configuration["Import:InboxPath"];
        if (string.IsNullOrWhiteSpace(configuredInbox))
        {
            logger.LogError("Set Import:InboxPath to run the legacy import");
            return 1;
        }

        var inbox = Path.GetFullPath(configuredInbox);
        var processing = Path.Combine(inbox, "processing");
        var archive = Path.GetFullPath(configuration["Import:ArchivePath"] ?? Path.Combine(inbox, "archive"));
        if (Path.GetRelativePath(inbox, archive) == "." || Path.GetRelativePath(processing, archive) == ".")
        {
            logger.LogError("The import archive must be separate from the inbox and processing directories");
            return 1;
        }

        Directory.CreateDirectory(processing);
        Directory.CreateDirectory(archive);
        using var inboxLock = File.Open(Path.Combine(inbox, ".import.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var files = CsvFiles(processing).Select(path => (Path: path, Claimed: true))
            .Concat(CsvFiles(inbox).Select(path => (Path: path, Claimed: false)));

        var exitCode = 0;
        foreach (var (path, claimed) in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var runId = Guid.NewGuid();
            try
            {
                var claimedPath = path;
                if (!claimed)
                {
                    claimedPath = Path.Combine(processing, Path.GetFileName(path));
                    // The inbox lock protects this check and the same-volume rename.
                    if (File.Exists(claimedPath))
                        throw new IOException("A file with this name is already in processing.");
                    File.Move(path, claimedPath, overwrite: true);
                }

                await ProcessFileAsync(claimedPath, archive, runId, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Import {RunId} failed for {FileName}", runId, Path.GetFileName(path));
                exitCode = 1;
            }
        }

        return exitCode;
    }

    private static IEnumerable<string> CsvFiles(string directory) =>
        Directory.EnumerateFiles(directory)
            .Where(path => path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)
                && !path.EndsWith(".rejects.csv", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal);

    private async Task ProcessFileAsync(string path, string archive, Guid runId, CancellationToken cancellationToken)
    {
        var startedAt = clock.GetUtcNow();
        var fileName = Path.GetFileName(path);
        string hash;
        LegacyExport export;
        await using (var file = File.OpenRead(path))
        {
            hash = Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken));
            file.Position = 0;
            export = LegacyExport.Read(file, cancellationToken);
        }

        var (run, rejects) = await LoadAsync(export, runId, fileName, hash, startedAt, cancellationToken);
        if (run.Id == runId)
        {
            logger.LogInformation(
                "Import {RunId} loaded {FileName}: read {RowsRead}, inserted {Inserted}, updated {Updated}, skipped {Skipped}, rejected {Rejected}",
                run.Id, fileName, run.RowsRead, run.Inserted, run.Updated, run.Skipped, run.Rejected);
        }
        else
        {
            logger.LogInformation("Import {RunId} skipped {FileName}; hash {Sha256} was loaded by {PreviousRunId}",
                runId, fileName, hash, run.Id);
        }

        // Keep the input in processing until the sidecar is written. If archiving fails after commit,
        // the next run recognizes the hash and can finish archiving without another database write.
        var destination = Path.Combine(archive, hash);
        Directory.CreateDirectory(destination);
        if (rejects.Count > 0)
        {
            const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = ownerOnly;
            await using var file = new FileStream(Path.Combine(destination, fileName + ".rejects.csv"), options);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(file.SafeFileHandle, ownerOnly);
            await using var writer = new StreamWriter(file);
            await writer.WriteLineAsync("OriginalRow,Reason".AsMemory(), cancellationToken);
            foreach (var reject in rejects)
                await writer.WriteLineAsync(reject.AsMemory(), cancellationToken);
        }

        File.Move(path, Path.Combine(destination, fileName), overwrite: true);
    }

    private async Task<(ImportRun Run, List<string> Rejects)> LoadAsync(LegacyExport export, Guid runId,
        string fileName, string hash, DateTimeOffset startedAt, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var previous = await db.ImportRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Sha256 == hash, ct);
            if (previous is not null && previous.Rejected == export.Rejects.Count)
                return (previous, export.Rejects);

            var rejects = new List<string>(export.Rejects);
            var run = previous ?? new ImportRun
            {
                Id = runId,
                FileName = fileName,
                Sha256 = hash,
                StartedAt = startedAt,
                RowsRead = export.Applications.Count + export.Rejects.Count,
            };
            var actor = $"import:{runId}";
            var note = $"Imported from {fileName}";

            foreach (var (row, originalLine) in export.Applications)
            {
                var existing = await db.Applications.SingleOrDefaultAsync(a => a.LegacyId == row.LegacyId, ct);
                if (existing is not null && existing.ApplicantId != row.ApplicantId)
                {
                    rejects.Add(LegacyExport.FormatReject(originalLine,
                        "applicant changed for an existing legacy record; needs manual review"));
                    continue;
                }

                // A committed file can regenerate ownership rejects from the stored owners.
                if (previous is not null)
                    continue;

                if (existing is null)
                {
                    // Use a fresh entity so a retry never reuses a database-generated key.
                    var application = new LicenseApplication
                    {
                        LegacyId = row.LegacyId,
                        ApplicantId = row.ApplicantId,
                        ApplicantName = row.ApplicantName,
                        LicenseType = row.LicenseType,
                    };
                    Apply(application, row, actor, note);
                    db.Applications.Add(application);
                    run.Inserted++;
                }
                else if (existing.LegacyUpdatedAt is null || row.LegacyUpdatedAt > existing.LegacyUpdatedAt)
                {
                    Apply(existing, row, actor, note);
                    run.Updated++;
                }
                else
                {
                    run.Skipped++;
                    continue;
                }

                await db.SaveChangesAsync(ct);
                db.ChangeTracker.Clear();
            }

            if (previous is not null)
                return (previous, rejects);

            run.Rejected = rejects.Count;
            run.EndedAt = clock.GetUtcNow();
            db.ImportRuns.Add(run);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return (run, rejects);
        }, cancellationToken);
    }

    private void Apply(LicenseApplication application, LicenseApplication row, string actor, string note)
    {
        if (application.Status != row.Status)
        {
            application.History.Add(new StatusChange
            {
                From = application.Status,
                To = row.Status,
                ChangedBy = actor,
                Note = note,
                ChangedAt = clock.GetUtcNow(),
            });
            application.ReviewerId = null;
            application.DecidedAt = null;
        }

        application.LegacyUpdatedAt = row.LegacyUpdatedAt;
        application.ApplicantName = row.ApplicantName;
        application.LicenseType = row.LicenseType;
        application.Status = row.Status;
        application.CreatedAt = row.CreatedAt;
        application.SubmittedAt = row.SubmittedAt;
    }
}
