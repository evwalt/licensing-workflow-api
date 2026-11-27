-- Applies one status change and writes its audit row in a single transaction.
-- The UPDATE only matches if the application is still in @FromStatus, so if two reviewers act on the
-- same record at once, the second call changes nothing and reports @Applied = 0 instead of
-- overwriting the first decision. The API checks the workflow rules before calling this.
CREATE OR ALTER PROCEDURE dbo.usp_RecordTransition
    @ApplicationId int,
    @FromStatus nvarchar(20),
    @ToStatus nvarchar(20),
    @ChangedBy nvarchar(200),
    @Note nvarchar(1000) = NULL,
    @ChangedAt datetimeoffset,
    @Applied bit OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    BEGIN TRANSACTION;

    UPDATE dbo.Applications
    SET Status = @ToStatus,
        SubmittedAt = CASE WHEN @ToStatus = N'Submitted' THEN @ChangedAt ELSE SubmittedAt END,
        ReviewerId = CASE WHEN @ToStatus = N'UnderReview' THEN @ChangedBy ELSE ReviewerId END,
        DecidedAt = CASE WHEN @ToStatus IN (N'Approved', N'Denied') THEN @ChangedAt ELSE DecidedAt END
    WHERE Id = @ApplicationId
      AND Status = @FromStatus;

    IF @@ROWCOUNT = 0
    BEGIN
        ROLLBACK TRANSACTION;
        SET @Applied = 0;
        RETURN;
    END

    INSERT INTO dbo.StatusChanges (LicenseApplicationId, [From], [To], ChangedBy, Note, ChangedAt)
    VALUES (@ApplicationId, @FromStatus, @ToStatus, @ChangedBy, @Note, @ChangedAt);

    COMMIT TRANSACTION;
    SET @Applied = 1;
END
