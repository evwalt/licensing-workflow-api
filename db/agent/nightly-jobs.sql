-- Written and checked against the Agent procedure documentation and with a T-SQL parser. Not deployed.
-- On Windows, run sqlcmd -b -v LicensingDatabase=LicensingWorkflow ReportingJobOwner=LicensingReportingJob -i db/agent/nightly-jobs.sql.
-- Run as sysadmin to read msdb.dbo.sysjobs and assign a separate job owner.
-- Install the reporting schema first. Use a dedicated login with EXECUTE on the load procedure.
-- This script provisions one job per instance. Manage changes to an existing job in Agent.
USE msdb;
GO

SET XACT_ABORT ON;

IF ISNULL(IS_SRVROLEMEMBER(N'sysadmin'), 0) <> 1
    THROW 50015, 'Run this installer as sysadmin to read msdb.dbo.sysjobs and assign the job owner.', 1;

DECLARE @JobName sysname = N'Licensing Workflow - Nightly Reporting',
        @DatabaseName sysname = N'$(LicensingDatabase)',
        @JobOwner sysname = N'$(ReportingJobOwner)',
        @JobId uniqueidentifier,
        @Result int;

BEGIN TRY
    BEGIN TRANSACTION;

    -- Use the job name as the install key. An existing job keeps its settings and history.
    IF NOT EXISTS (SELECT 1 FROM dbo.sysjobs WITH (UPDLOCK, HOLDLOCK) WHERE name = @JobName)
    BEGIN
        IF IS_SRVROLEMEMBER(N'sysadmin', @JobOwner) = 1
            THROW 50016, 'Use a non-sysadmin login for the reporting job owner.', 1;

        EXEC @Result = dbo.sp_add_job
            @job_name = @JobName,
            @enabled = 1,
            @description = N'Load application decisions for reporting.',
            @owner_login_name = @JobOwner,
            @job_id = @JobId OUTPUT;
        IF @Result <> 0
            THROW 50010, 'Could not create the nightly reporting job.', 1;

        EXEC @Result = dbo.sp_add_jobstep
            @job_id = @JobId,
            @step_name = N'Load application decisions',
            @subsystem = N'TSQL',
            @database_name = @DatabaseName,
            @command = N'EXEC reporting.usp_LoadApplicationDecisions;',
            @retry_attempts = 2,
            @retry_interval = 5;
        IF @Result <> 0
            THROW 50011, 'Could not add the reporting job step.', 1;

        EXEC @Result = dbo.sp_add_jobschedule
            @job_id = @JobId,
            @name = N'Licensing Workflow - Daily at 02:00',
            @enabled = 1,
            @freq_type = 4,
            @freq_interval = 1,
            @active_start_time = 020000;
        IF @Result <> 0
            THROW 50012, 'Could not add the reporting schedule.', 1;

        EXEC @Result = dbo.sp_add_jobserver @job_id = @JobId;
        IF @Result <> 0
            THROW 50013, 'Could not assign the reporting job to the local server.', 1;
    END;

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF XACT_STATE() <> 0
        ROLLBACK TRANSACTION;
    THROW;
END CATCH;
GO

-- Windows example for a separate nightly import job and schedule. The executable
-- and proxy would need to be provisioned. Configure a CmdExec proxy with only
-- the file and API access the executable needs. Exit code 0 signals success.
-- EXEC msdb.dbo.sp_add_jobstep
--     @job_name = N'Licensing Workflow - Nightly Import',
--     @step_name = N'Import the CRM export',
--     @subsystem = N'CmdExec',
--     @command = N'"C:\Licensing\Import\LegacyImport.exe" --inbox "D:\Licensing\Inbox"',
--     @proxy_name = N'LicensingImportCmdExec',
--     @cmdexec_success_code = 0;
-- EXEC msdb.dbo.sp_add_jobschedule
--     @job_name = N'Licensing Workflow - Nightly Import',
--     @name = N'Licensing Workflow - Daily at 01:00',
--     @freq_type = 4,
--     @freq_interval = 1,
--     @active_start_time = 010000;
