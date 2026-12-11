-- Expand: safe while the previous release is serving requests.
SET XACT_ABORT ON;
SET LOCK_TIMEOUT 5000;
BEGIN TRANSACTION;

DECLARE @lockResult int;
EXEC @lockResult = sys.sp_getapplock
    @Resource = N'LicensingWorkflow.DecisionReceipts',
    @LockMode = 'Exclusive',
    @LockOwner = 'Transaction',
    @LockTimeout = 5000;
IF @lockResult < 0
    THROW 51000, 'Could not acquire the decision receipt migration lock.', 1;

IF OBJECT_ID(N'dbo.DecisionReceipts', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.DecisionReceipts (
        ApplicationId int NOT NULL,
        RequestKey char(64) NOT NULL,
        ToStatus nvarchar(20) NOT NULL,
        Note nvarchar(1000) NULL,
        Response nvarchar(max) NOT NULL,
        CONSTRAINT PK_DecisionReceipts PRIMARY KEY (ApplicationId, RequestKey),
        CONSTRAINT FK_DecisionReceipts_Applications FOREIGN KEY (ApplicationId)
            REFERENCES dbo.Applications(Id) ON DELETE CASCADE
    );
END;

COMMIT TRANSACTION;
