-- Days from submission to decision for every decided application.
-- The workload report averages this in the database (SQLite can't do this date math, so it averages in memory).
CREATE OR ALTER VIEW dbo.vw_DecisionTimes
AS
SELECT
    a.Id,
    a.LicenseType,
    a.Status,
    a.SubmittedAt,
    a.DecidedAt,
    CAST(DATEDIFF_BIG(SECOND, a.SubmittedAt, a.DecidedAt) AS float) / 86400.0 AS DaysToDecision
FROM dbo.Applications AS a
WHERE a.SubmittedAt IS NOT NULL
  AND a.DecidedAt IS NOT NULL;
