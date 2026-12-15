/* =====================================================================
   B1_ReportSecurity  /  schema RSM          (SQL Server 2016+)
   Run with sqlcmd or SSMS (SQLCMD mode not required). Idempotent.
   Company scope: every scoped table has CompanyDb. The value N'*' means
   "shared across all companies" (see RSM.Configuration 'PermissionScope').
   NO passwords, NO report contents are stored in any table here.
   ===================================================================== */
IF DB_ID(N'B1_ReportSecurity') IS NULL CREATE DATABASE B1_ReportSecurity;
GO
USE B1_ReportSecurity;
GO
IF SCHEMA_ID(N'RSM') IS NULL EXEC(N'CREATE SCHEMA RSM AUTHORIZATION dbo;');
GO

/* ---------- Users: SAP user mapping + security account status ---------- */
IF OBJECT_ID(N'RSM.Users') IS NULL
CREATE TABLE RSM.Users(
  UserId        INT IDENTITY(1,1) CONSTRAINT PK_RSM_Users PRIMARY KEY,
  CompanyDb     NVARCHAR(128) NOT NULL,
  SapUserCode   NVARCHAR(50)  NOT NULL,          -- OUSR.USER_CODE
  SapUserSign   INT           NULL,              -- OUSR.USERID
  DisplayName   NVARCHAR(150) NULL,
  IsSapSuperUser BIT          NOT NULL CONSTRAINT DF_RSM_Users_Su DEFAULT(0), -- cache only; broker re-verifies against OUSR
  IsActive      BIT           NOT NULL CONSTRAINT DF_RSM_Users_Act DEFAULT(1),
  CreatedAtUtc  DATETIME2(3)  NOT NULL CONSTRAINT DF_RSM_Users_C DEFAULT(SYSUTCDATETIME()),
  CreatedBy     NVARCHAR(50)  NULL,
  UpdatedAtUtc  DATETIME2(3)  NULL,
  UpdatedBy     NVARCHAR(50)  NULL,
  CONSTRAINT UQ_RSM_Users UNIQUE(CompanyDb, SapUserCode)
);
GO
/* ---------- Administrators (independent of SAP superuser) ---------- */
IF OBJECT_ID(N'RSM.Administrators') IS NULL
CREATE TABLE RSM.Administrators(
  AdminId       INT IDENTITY(1,1) CONSTRAINT PK_RSM_Admins PRIMARY KEY,
  CompanyDb     NVARCHAR(128) NOT NULL,          -- N'*' = admin for all companies
  SapUserCode   NVARCHAR(50)  NOT NULL,
  IsActive      BIT           NOT NULL CONSTRAINT DF_RSM_Admins_Act DEFAULT(1),
  GrantedBy     NVARCHAR(50)  NOT NULL,
  CreatedAtUtc  DATETIME2(3)  NOT NULL CONSTRAINT DF_RSM_Admins_C DEFAULT(SYSUTCDATETIME()),
  RevokedAtUtc  DATETIME2(3)  NULL,
  CONSTRAINT UQ_RSM_Admins UNIQUE(CompanyDb, SapUserCode)
);
GO
/* ---------- Report catalog (mirror of RDOC metadata, no layout bytes) ---------- */
IF OBJECT_ID(N'RSM.Reports') IS NULL
CREATE TABLE RSM.Reports(
  ReportId      INT IDENTITY(1,1) CONSTRAINT PK_RSM_Reports PRIMARY KEY,
  CompanyDb     NVARCHAR(128) NOT NULL,
  DocCode       NVARCHAR(20)  NOT NULL,          -- RDOC.DocCode
  DocName       NVARCHAR(200) NULL,
  Author        NVARCHAR(100) NULL,
  Notes         NVARCHAR(500) NULL,
  TypeCode      NVARCHAR(20)  NULL,              -- RDOC.TypeCode
  ReportKind    TINYINT       NOT NULL CONSTRAINT DF_RSM_Reports_K DEFAULT(0)
                CONSTRAINT CK_RSM_Reports_K CHECK (ReportKind IN (0,1,2)), -- 0 unknown, 1 standalone, 2 document layout
  FrgnReport    NVARCHAR(10)  NULL,
  RobjCode      NVARCHAR(50)  NULL,
  ExtName       NVARCHAR(200) NULL,
  RdocCreateDate DATETIME2(0) NULL,
  RdocUpdateDate DATETIME2(0) NULL,
  RdocStatus    NVARCHAR(10)  NULL,
  RptHash       NVARCHAR(128) NULL,              -- change detection
  IsActive      BIT           NOT NULL CONSTRAINT DF_RSM_Reports_Act DEFAULT(1),
  FirstSeenUtc  DATETIME2(3)  NOT NULL CONSTRAINT DF_RSM_Reports_F DEFAULT(SYSUTCDATETIME()),
  LastSyncUtc   DATETIME2(3)  NOT NULL CONSTRAINT DF_RSM_Reports_L DEFAULT(SYSUTCDATETIME()),
  CONSTRAINT UQ_RSM_Reports UNIQUE(CompanyDb, DocCode)
);
GO
/* ---------- Permissions: default deny = absence of a row ---------- */
IF OBJECT_ID(N'RSM.UserReportPermissions') IS NULL
CREATE TABLE RSM.UserReportPermissions(
  PermissionId  INT IDENTITY(1,1) CONSTRAINT PK_RSM_Perm PRIMARY KEY,
  CompanyDb     NVARCHAR(128) NOT NULL,          -- N'*' = shared scope
  SapUserCode   NVARCHAR(50)  NOT NULL,
  DocCode       NVARCHAR(20)  NOT NULL,
  CanView       BIT NOT NULL CONSTRAINT DF_RSM_P_V  DEFAULT(0),
  CanPrint      BIT NOT NULL CONSTRAINT DF_RSM_P_P  DEFAULT(0),
  CanReprint    BIT NOT NULL CONSTRAINT DF_RSM_P_R  DEFAULT(0),
  CanExport     BIT NOT NULL CONSTRAINT DF_RSM_P_E  DEFAULT(0),
  CanUseDocLayouts BIT NOT NULL CONSTRAINT DF_RSM_P_D DEFAULT(0),
  IsActive      BIT NOT NULL CONSTRAINT DF_RSM_P_A DEFAULT(1),
  GrantedBy     NVARCHAR(50) NOT NULL,
  CreatedAtUtc  DATETIME2(3) NOT NULL CONSTRAINT DF_RSM_P_C DEFAULT(SYSUTCDATETIME()),
  UpdatedAtUtc  DATETIME2(3) NULL,
  UpdatedBy     NVARCHAR(50) NULL,
  CONSTRAINT UQ_RSM_Perm UNIQUE(CompanyDb, SapUserCode, DocCode)
);
CREATE INDEX IX_RSM_Perm_User ON RSM.UserReportPermissions(CompanyDb, SapUserCode) WHERE IsActive=1;
GO
/* ---------- Export credentials: hash only ---------- */
IF OBJECT_ID(N'RSM.UserCredentials') IS NULL
CREATE TABLE RSM.UserCredentials(
  CredentialId  INT IDENTITY(1,1) CONSTRAINT PK_RSM_Cred PRIMARY KEY,
  CompanyDb     NVARCHAR(128) NOT NULL,
  SapUserCode   NVARCHAR(50)  NOT NULL,
  Algorithm     VARCHAR(20)   NOT NULL CONSTRAINT DF_RSM_Cr_Alg DEFAULT('PBKDF2-SHA256'),
  Iterations    INT           NOT NULL,
  Salt          VARBINARY(32) NOT NULL,
  PasswordHash  VARBINARY(64) NOT NULL,
  Status        VARCHAR(12)   NOT NULL CONSTRAINT DF_RSM_Cr_S DEFAULT('Active')
                CONSTRAINT CK_RSM_Cr_S CHECK (Status IN ('Active','Locked','Expired','Disabled','MustChange')),
  FailedAttempts INT          NOT NULL CONSTRAINT DF_RSM_Cr_F DEFAULT(0),
  LockedUntilUtc DATETIME2(3) NULL,
  ExpiresAtUtc  DATETIME2(3)  NULL,
  LastSuccessUtc DATETIME2(3) NULL,
  LastFailureUtc DATETIME2(3) NULL,
  AssignedBy    NVARCHAR(50)  NOT NULL,
  CreatedAtUtc  DATETIME2(3)  NOT NULL CONSTRAINT DF_RSM_Cr_C DEFAULT(SYSUTCDATETIME()),
  UpdatedAtUtc  DATETIME2(3)  NULL,
  CONSTRAINT UQ_RSM_Cred UNIQUE(CompanyDb, SapUserCode)
);
GO
IF OBJECT_ID(N'RSM.CredentialHistory') IS NULL
CREATE TABLE RSM.CredentialHistory(
  HistoryId     BIGINT IDENTITY(1,1) CONSTRAINT PK_RSM_CredH PRIMARY KEY,
  CompanyDb     NVARCHAR(128) NOT NULL,
  SapUserCode   NVARCHAR(50)  NOT NULL,
  EventType     VARCHAR(20)   NOT NULL CONSTRAINT CK_RSM_CrH_E CHECK (EventType IN ('Assigned','Reset','Changed','Locked','Unlocked','Expired','Disabled')),
  PerformedBy   NVARCHAR(50)  NOT NULL,
  Reason        NVARCHAR(300) NULL,
  EventUtc      DATETIME2(3)  NOT NULL CONSTRAINT DF_RSM_CrH_U DEFAULT(SYSUTCDATETIME())
);
CREATE INDEX IX_RSM_CrH_User ON RSM.CredentialHistory(CompanyDb, SapUserCode, EventUtc DESC);
GO
/* ---------- Document type map (layout type -> SAP object type) ---------- */
IF OBJECT_ID(N'RSM.DocumentTypeMap') IS NULL
CREATE TABLE RSM.DocumentTypeMap(
  MapId         INT IDENTITY(1,1) CONSTRAINT PK_RSM_DTM PRIMARY KEY,
  ObjectType    NVARCHAR(20)  NOT NULL,          -- SAP object type, e.g. 13
  HeaderTable   NVARCHAR(30)  NOT NULL,          -- e.g. OINV
  KeyColumn     NVARCHAR(30)  NOT NULL CONSTRAINT DF_RSM_DTM_K DEFAULT('DocEntry'),
  Description   NVARCHAR(100) NULL,
  RdocTypeCode  NVARCHAR(20)  NULL,              -- fill from Phase 0 probe: RDOC.TypeCode values per layout type (NOT assumed)
  IsActive      BIT NOT NULL CONSTRAINT DF_RSM_DTM_A DEFAULT(1),
  CONSTRAINT UQ_RSM_DTM UNIQUE(ObjectType)
);
GO
/* ---------- Execution sessions ---------- */
IF OBJECT_ID(N'RSM.ExecutionSession') IS NULL
CREATE TABLE RSM.ExecutionSession(
  SessionId     UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_RSM_Sess PRIMARY KEY CONSTRAINT DF_RSM_Sess_Id DEFAULT(NEWSEQUENTIALID()),
  CompanyDb     NVARCHAR(128) NOT NULL,
  SapUserCode   NVARCHAR(50)  NOT NULL,
  DocCode       NVARCHAR(20)  NOT NULL,
  ObjectType    NVARCHAR(20)  NULL,
  DocumentKey   NVARCHAR(100) NULL,              -- e.g. DocEntry for document layouts
  ParamFingerprint VARBINARY(32) NULL,           -- SHA-256 of normalized parameter values (values themselves not stored)
  ClientHost    NVARCHAR(100) NULL,
  StartedUtc    DATETIME2(3)  NOT NULL CONSTRAINT DF_RSM_Sess_S DEFAULT(SYSUTCDATETIME()),
  ExpiresUtc    DATETIME2(3)  NOT NULL,
  EndedUtc      DATETIME2(3)  NULL,
  Result        VARCHAR(12)   NOT NULL CONSTRAINT DF_RSM_Sess_R DEFAULT('Started')
                CONSTRAINT CK_RSM_Sess_R CHECK (Result IN ('Started','Rendered','Denied','Failed','Expired')),
  Reason        NVARCHAR(300) NULL
);
CREATE INDEX IX_RSM_Sess_User ON RSM.ExecutionSession(CompanyDb, SapUserCode, StartedUtc DESC);
GO
/* ---------- Print / reprint ---------- */
IF OBJECT_ID(N'RSM.PrintHistory') IS NULL
CREATE TABLE RSM.PrintHistory(
  PrintId       BIGINT IDENTITY(1,1) CONSTRAINT PK_RSM_Print PRIMARY KEY,
  SessionId     UNIQUEIDENTIFIER NOT NULL CONSTRAINT FK_RSM_Print_Sess REFERENCES RSM.ExecutionSession(SessionId),
  CompanyDb     NVARCHAR(128) NOT NULL,
  SapUserCode   NVARCHAR(50)  NOT NULL,
  DocCode       NVARCHAR(20)  NOT NULL,
  ObjectType    NVARCHAR(20)  NULL,
  DocumentKey   NVARCHAR(100) NULL,
  InstanceKey   VARBINARY(32) NOT NULL,          -- SHA-256(company|docCode|objectType|documentKey) or, for standalone reports, |paramFingerprint
  IsReprint     BIT           NOT NULL,
  AuthResult    VARCHAR(10)   NOT NULL CONSTRAINT CK_RSM_Print_A CHECK (AuthResult IN ('Allowed','Denied')),
  ReprintAuthOk BIT           NULL,
  Result        VARCHAR(12)   NOT NULL CONSTRAINT CK_RSM_Print_R CHECK (Result IN ('Requested','Completed','Failed','Cancelled')),
  Reason        NVARCHAR(300) NULL,
  RequestedUtc  DATETIME2(3)  NOT NULL CONSTRAINT DF_RSM_Print_Q DEFAULT(SYSUTCDATETIME()),
  CompletedUtc  DATETIME2(3)  NULL
);
CREATE INDEX IX_RSM_Print_Inst ON RSM.PrintHistory(CompanyDb, DocCode, InstanceKey, Result);
-- Only one completed first print per instance; concurrent first-print attempts cannot both succeed.
CREATE UNIQUE INDEX UX_RSM_Print_First ON RSM.PrintHistory(CompanyDb, DocCode, InstanceKey) WHERE IsReprint=0 AND Result='Completed';
GO
/* ---------- Export ---------- */
IF OBJECT_ID(N'RSM.ExportHistory') IS NULL
CREATE TABLE RSM.ExportHistory(
  ExportId      BIGINT IDENTITY(1,1) CONSTRAINT PK_RSM_Exp PRIMARY KEY,
  SessionId     UNIQUEIDENTIFIER NOT NULL CONSTRAINT FK_RSM_Exp_Sess REFERENCES RSM.ExecutionSession(SessionId),
  CompanyDb     NVARCHAR(128) NOT NULL,
  SapUserCode   NVARCHAR(50)  NOT NULL,
  DocCode       NVARCHAR(20)  NOT NULL,
  Format        VARCHAR(10)   NOT NULL CONSTRAINT CK_RSM_Exp_F CHECK (Format IN ('XLSX','CSV','TXT','TAB','DOCX','PDF','OTHER')),
  ProtectionMethod VARCHAR(20) NULL CONSTRAINT CK_RSM_Exp_M CHECK (ProtectionMethod IN ('OfficeEncryption','PdfEncryption','EncryptedZip')),
  AuthResult    VARCHAR(10)   NOT NULL CONSTRAINT CK_RSM_Exp_A CHECK (AuthResult IN ('Allowed','Denied')),
  PasswordOk    BIT           NULL,
  ProtectionVerified BIT      NULL,              -- file was re-opened WITHOUT password and rejected
  Result        VARCHAR(12)   NOT NULL CONSTRAINT CK_RSM_Exp_R CHECK (Result IN ('Requested','Completed','Failed','Denied')),
  Reason        NVARCHAR(300) NULL,
  FileSizeBytes BIGINT        NULL,
  RequestedUtc  DATETIME2(3)  NOT NULL CONSTRAINT DF_RSM_Exp_Q DEFAULT(SYSUTCDATETIME()),
  CompletedUtc  DATETIME2(3)  NULL
);
CREATE INDEX IX_RSM_Exp_User ON RSM.ExportHistory(CompanyDb, SapUserCode, RequestedUtc DESC);
GO
/* ---------- Configuration ---------- */
IF OBJECT_ID(N'RSM.Configuration') IS NULL
CREATE TABLE RSM.Configuration(
  ConfigKey     NVARCHAR(100) NOT NULL CONSTRAINT PK_RSM_Cfg PRIMARY KEY,
  ConfigValue   NVARCHAR(500) NOT NULL,
  Description   NVARCHAR(300) NULL,
  UpdatedAtUtc  DATETIME2(3)  NOT NULL CONSTRAINT DF_RSM_Cfg_U DEFAULT(SYSUTCDATETIME()),
  UpdatedBy     NVARCHAR(50)  NULL
);
GO
/* ---------- Audit log: append-only, hash-chained ---------- */
IF OBJECT_ID(N'RSM.AuditLog') IS NULL
CREATE TABLE RSM.AuditLog(
  AuditId       BIGINT IDENTITY(1,1) CONSTRAINT PK_RSM_Audit PRIMARY KEY,
  EventUtc      DATETIME2(3)  NOT NULL CONSTRAINT DF_RSM_Aud_U DEFAULT(SYSUTCDATETIME()),
  CompanyDb     NVARCHAR(128) NULL,
  SapUserCode   NVARCHAR(50)  NULL,
  Action        NVARCHAR(60)  NOT NULL,          -- e.g. ReportPreview, PrintCompleted, ExportDenied, PermissionChanged
  DocCode       NVARCHAR(20)  NULL,
  DocumentKey   NVARCHAR(100) NULL,
  SessionId     UNIQUEIDENTIFIER NULL,
  Result        VARCHAR(10)   NOT NULL,          -- Success / Denied / Failed
  Reason        NVARCHAR(300) NULL,              -- never passwords or report data
  PrevHash      VARBINARY(32) NULL,
  RowHash       VARBINARY(32) NULL
);
CREATE INDEX IX_RSM_Aud_When ON RSM.AuditLog(EventUtc DESC);
CREATE INDEX IX_RSM_Aud_User ON RSM.AuditLog(CompanyDb, SapUserCode, EventUtc DESC);
GO
IF OBJECT_ID(N'RSM.trg_AuditLog_NoChange') IS NOT NULL DROP TRIGGER RSM.trg_AuditLog_NoChange;
GO
CREATE TRIGGER RSM.trg_AuditLog_NoChange ON RSM.AuditLog INSTEAD OF UPDATE, DELETE AS
BEGIN SET NOCOUNT ON; RAISERROR(N'RSM.AuditLog is append-only.',16,1); END;
GO
/* ---------- Seed data ---------- */
MERGE RSM.Configuration AS t USING (VALUES
 (N'PermissionScope',N'Company',N'Company = permissions per company DB; Shared = rows with CompanyDb=* apply to every company'),
 (N'MaxFailedCredentialAttempts',N'5',N'Lock export credential after N failures'),
 (N'CredentialLockMinutes',N'15',N'Lockout duration'),
 (N'CredentialExpiryDays',N'90',N'0 = never'),
 (N'Pbkdf2Iterations',N'210000',N'PBKDF2-SHA256 iterations for new credentials'),
 (N'SessionMinutes',N'30',N'Execution session lifetime'),
 (N'AllowedExportFormats',N'XLSX,CSV,TXT,TAB,DOCX,PDF',N'Anything else is refused')
) AS s(k,v,d) ON t.ConfigKey=s.k
WHEN NOT MATCHED THEN INSERT(ConfigKey,ConfigValue,Description) VALUES(s.k,s.v,s.d);
GO
-- Standard SAP object types (header table, DocEntry key). RdocTypeCode is intentionally NULL until verified by the probe.
MERGE RSM.DocumentTypeMap AS t USING (VALUES
 (N'13',N'OINV',N'A/R Invoice'),(N'14',N'ORIN',N'A/R Credit Memo'),(N'15',N'ODLN',N'Delivery'),
 (N'17',N'ORDR',N'Sales Order'),(N'18',N'OPCH',N'A/P Invoice'),(N'20',N'OPDN',N'Goods Receipt PO'),
 (N'22',N'OPOR',N'Purchase Order'),(N'23',N'OQUT',N'Sales Quotation'),
 (N'24',N'ORCT',N'Incoming Payment'),(N'46',N'OVPM',N'Outgoing Payment')
) AS s(o,h,d) ON t.ObjectType=s.o
WHEN NOT MATCHED THEN INSERT(ObjectType,HeaderTable,Description) VALUES(s.o,s.h,s.d);
GO
/* ---------- Roles (least privilege) ---------- */
IF DATABASE_PRINCIPAL_ID(N'RSM_Broker') IS NULL CREATE ROLE RSM_Broker;
IF DATABASE_PRINCIPAL_ID(N'RSM_AuditReader') IS NULL CREATE ROLE RSM_AuditReader;
GRANT SELECT,INSERT,UPDATE ON SCHEMA::RSM TO RSM_Broker;
DENY  DELETE ON SCHEMA::RSM TO RSM_Broker;
DENY  UPDATE,DELETE ON RSM.AuditLog TO RSM_Broker;
GRANT SELECT ON RSM.AuditLog TO RSM_AuditReader;
GRANT EXECUTE ON SCHEMA::RSM TO RSM_Broker;
-- Ordinary SAP users and the add-on's DI connection get NO rights here. Only the broker's service account joins RSM_Broker.
GO
/* ---------- Procedures ---------- */
CREATE OR ALTER PROCEDURE RSM.usp_AppendAudit
  @CompanyDb NVARCHAR(128)=NULL,@SapUserCode NVARCHAR(50)=NULL,@Action NVARCHAR(60),@DocCode NVARCHAR(20)=NULL,
  @DocumentKey NVARCHAR(100)=NULL,@SessionId UNIQUEIDENTIFIER=NULL,@Result VARCHAR(10),@Reason NVARCHAR(300)=NULL
AS
BEGIN
  SET NOCOUNT ON;
  DECLARE @rc INT; BEGIN TRAN;
  EXEC @rc = sp_getapplock @Resource=N'RSM.AuditChain',@LockMode=N'Exclusive',@LockOwner=N'Transaction',@LockTimeout=10000;
  IF @rc < 0 BEGIN ROLLBACK; RAISERROR(N'Audit chain busy.',16,1); RETURN; END
  DECLARE @prev VARBINARY(32)=(SELECT TOP 1 RowHash FROM RSM.AuditLog ORDER BY AuditId DESC);
  DECLARE @now DATETIME2(3)=SYSUTCDATETIME();
  DECLARE @h VARBINARY(32)=HASHBYTES('SHA2_256', CONCAT(ISNULL(CONVERT(VARCHAR(64),@prev,2),''),'|',CONVERT(VARCHAR(30),@now,126),'|',
        ISNULL(@CompanyDb,''),'|',ISNULL(@SapUserCode,''),'|',@Action,'|',ISNULL(@DocCode,''),'|',ISNULL(@DocumentKey,''),'|',
        ISNULL(CONVERT(VARCHAR(36),@SessionId),''),'|',@Result,'|',ISNULL(@Reason,'')));
  INSERT RSM.AuditLog(EventUtc,CompanyDb,SapUserCode,Action,DocCode,DocumentKey,SessionId,Result,Reason,PrevHash,RowHash)
  VALUES(@now,@CompanyDb,@SapUserCode,@Action,@DocCode,@DocumentKey,@SessionId,@Result,@Reason,@prev,@h);
  COMMIT;
END;
GO
-- Default-deny decision. Returns one row: Allowed, Reason. @Permission: VIEW|PRINT|REPRINT|EXPORT|DOCLAYOUT
CREATE OR ALTER PROCEDURE RSM.usp_CheckPermission
  @CompanyDb NVARCHAR(128),@SapUserCode NVARCHAR(50),@DocCode NVARCHAR(20),@Permission VARCHAR(10),@IsSapSuperUser BIT
AS
BEGIN
  SET NOCOUNT ON;
  DECLARE @scope NVARCHAR(20)=ISNULL((SELECT ConfigValue FROM RSM.Configuration WHERE ConfigKey=N'PermissionScope'),N'Company');
  DECLARE @co NVARCHAR(128)=CASE WHEN @scope=N'Shared' THEN N'*' ELSE @CompanyDb END;
  IF NOT EXISTS(SELECT 1 FROM RSM.Users WHERE CompanyDb=@CompanyDb AND SapUserCode=@SapUserCode AND IsActive=1)
     AND @IsSapSuperUser=0
  BEGIN SELECT CAST(0 AS BIT) Allowed, N'User not registered or inactive' Reason; RETURN; END
  IF @IsSapSuperUser=1 OR EXISTS(SELECT 1 FROM RSM.Administrators WHERE SapUserCode=@SapUserCode AND IsActive=1 AND CompanyDb IN(@CompanyDb,N'*'))
  BEGIN SELECT CAST(1 AS BIT) Allowed, N'Administrator' Reason; RETURN; END
  IF EXISTS(SELECT 1 FROM RSM.UserReportPermissions p
            WHERE p.CompanyDb=@co AND p.SapUserCode=@SapUserCode AND p.DocCode=@DocCode AND p.IsActive=1
              AND ((@Permission='VIEW' AND p.CanView=1) OR (@Permission='PRINT' AND p.CanPrint=1) OR (@Permission='REPRINT' AND p.CanReprint=1)
                OR (@Permission='EXPORT' AND p.CanExport=1) OR (@Permission='DOCLAYOUT' AND p.CanUseDocLayouts=1)))
    SELECT CAST(1 AS BIT) Allowed, N'Granted' Reason;
  ELSE SELECT CAST(0 AS BIT) Allowed, N'No grant (default deny)' Reason;
END;
GO
PRINT 'B1_ReportSecurity / RSM created.';
