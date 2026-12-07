-- Written and checked against the EF model and with a T-SQL parser. Not deployed.
-- Run in the application database with sqlcmd -b or SSMS after the EF tables exist.
IF SCHEMA_ID(N'reporting') IS NULL
    EXEC(N'CREATE SCHEMA reporting AUTHORIZATION dbo');
GO

IF OBJECT_ID(N'reporting.DimDate', N'U') IS NULL
    CREATE TABLE reporting.DimDate (
        DateKey date NOT NULL PRIMARY KEY
    );

IF OBJECT_ID(N'reporting.DimStatus', N'U') IS NULL
    CREATE TABLE reporting.DimStatus (
        StatusKey int IDENTITY NOT NULL PRIMARY KEY,
        StatusName nvarchar(20) NOT NULL UNIQUE
    );

IF OBJECT_ID(N'reporting.DimCredentialType', N'U') IS NULL
    CREATE TABLE reporting.DimCredentialType (
        CredentialTypeKey int IDENTITY NOT NULL PRIMARY KEY,
        LicenseType nvarchar(100) NOT NULL UNIQUE
    );

IF OBJECT_ID(N'reporting.FactApplicationDecision', N'U') IS NULL
    CREATE TABLE reporting.FactApplicationDecision (
        StatusChangeId int NOT NULL PRIMARY KEY,
        ApplicationId int NOT NULL,
        DecisionDate date NOT NULL REFERENCES reporting.DimDate (DateKey),
        StatusKey int NOT NULL REFERENCES reporting.DimStatus (StatusKey),
        CredentialTypeKey int NOT NULL REFERENCES reporting.DimCredentialType (CredentialTypeKey),
        ElapsedSeconds bigint NOT NULL
    );
GO

CREATE OR ALTER PROCEDURE reporting.usp_LoadApplicationDecisions
AS
BEGIN
    SET NOCOUNT ON;

    IF @@TRANCOUNT <> 0
        THROW 50001, 'Run the decision load without an open transaction.', 1;

    SET XACT_ABORT ON;
    SET IMPLICIT_TRANSACTIONS OFF;
    SET TRANSACTION ISOLATION LEVEL READ COMMITTED;

    DECLARE @LockResult int;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Serialize loads so concurrent runs cannot stage the same missing facts.
        EXEC @LockResult = sys.sp_getapplock
            @Resource = N'reporting.usp_LoadApplicationDecisions',
            @LockMode = N'Exclusive',
            @LockOwner = N'Transaction';
        IF @LockResult < 0
            THROW 50002, 'Could not acquire the decision load lock.', 1;

        -- Identity allocation order can differ from commit order.
        SELECT h.Id AS StatusChangeId,
               a.Id AS ApplicationId,
               CONVERT(date, SWITCHOFFSET(h.ChangedAt, '+00:00')) AS DecisionDate,
               h.[To] AS StatusName,
               a.LicenseType,
               DATEDIFF_BIG(SECOND, a.SubmittedAt, h.ChangedAt) AS ElapsedSeconds
        INTO #Decisions
        FROM dbo.StatusChanges AS h
        JOIN dbo.Applications AS a ON a.Id = h.LicenseApplicationId
        WHERE h.[To] IN (N'Approved', N'Denied')
          AND NOT EXISTS (
              SELECT 1 FROM reporting.FactApplicationDecision AS f WHERE f.StatusChangeId = h.Id
          );

        INSERT INTO reporting.DimDate (DateKey)
        SELECT DISTINCT d.DecisionDate FROM #Decisions AS d
        WHERE NOT EXISTS (SELECT 1 FROM reporting.DimDate WHERE DateKey = d.DecisionDate);

        INSERT INTO reporting.DimStatus (StatusName)
        SELECT DISTINCT d.StatusName FROM #Decisions AS d
        WHERE NOT EXISTS (SELECT 1 FROM reporting.DimStatus WHERE StatusName = d.StatusName);

        INSERT INTO reporting.DimCredentialType (LicenseType)
        SELECT DISTINCT d.LicenseType FROM #Decisions AS d
        WHERE NOT EXISTS (SELECT 1 FROM reporting.DimCredentialType WHERE LicenseType = d.LicenseType);

        INSERT INTO reporting.FactApplicationDecision
            (StatusChangeId, ApplicationId, DecisionDate, StatusKey, CredentialTypeKey, ElapsedSeconds)
        SELECT d.StatusChangeId, d.ApplicationId, d.DecisionDate,
               s.StatusKey, c.CredentialTypeKey, d.ElapsedSeconds
        FROM #Decisions AS d
        JOIN reporting.DimStatus AS s ON s.StatusName = d.StatusName
        JOIN reporting.DimCredentialType AS c ON c.LicenseType = d.LicenseType;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
GO
