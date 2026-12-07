# Data model

Status. The transactional diagram was checked against SQL Server DDL generated from the EF model. The reporting diagram was checked against the reporting script. The reporting schema was not deployed.

## Transactional tables

The application uses `EnsureCreated` instead of EF migrations. The diagram shows the SQL Server table names and types from [AppDbContext](../src/LicensingWorkflow.Api/Data/AppDbContext.cs) and [the domain model](../src/LicensingWorkflow.Api/Domain/LicenseApplication.cs). Both primary keys use identity columns. The required foreign key cascades deletes from `Applications` to `StatusChanges`. EF creates indexes on `Applications.ApplicantId`, `Applications.Status`, and `StatusChanges.LicenseApplicationId`.

```mermaid
erDiagram
    Applications ||--o{ StatusChanges : records
    Applications {
        int Id PK
        nvarchar(200) ApplicantId
        nvarchar(200) ApplicantName
        nvarchar(100) LicenseType
        nvarchar(20) Status
        datetimeoffset CreatedAt
        datetimeoffset SubmittedAt "nullable"
        datetimeoffset DecidedAt "nullable"
        nvarchar(max) ReviewerId "nullable"
    }
    StatusChanges {
        int Id PK
        int LicenseApplicationId FK
        nvarchar(20) From
        nvarchar(20) To
        nvarchar(200) ChangedBy
        nvarchar(1000) Note "nullable"
        datetimeoffset ChangedAt
    }
```

## Reporting star schema

The [reporting script](../db/reporting/star-schema.sql) creates these tables in the `reporting` schema. `StatusChangeId` and `ApplicationId` retain source identifiers without foreign keys to the transactional tables.

```mermaid
erDiagram
    DimDate ||--o{ FactApplicationDecision : dates
    DimStatus ||--o{ FactApplicationDecision : classifies
    DimCredentialType ||--o{ FactApplicationDecision : classifies
    DimDate {
        date DateKey PK
    }
    DimStatus {
        int StatusKey PK
        nvarchar(20) StatusName UK
    }
    DimCredentialType {
        int CredentialTypeKey PK
        nvarchar(100) LicenseType UK
    }
    FactApplicationDecision {
        int StatusChangeId PK
        int ApplicationId
        date DecisionDate FK
        int StatusKey FK
        int CredentialTypeKey FK
        bigint ElapsedSeconds
    }
```
