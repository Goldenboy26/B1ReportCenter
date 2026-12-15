-- Phase B3 additions (print / reprint gate). Rerunnable. Run in B1_ReportSecurity AFTER 01_ and 02_.
-- The decision "first print or reprint" is made HERE, inside one transaction that holds an application lock keyed by the instance key.
-- Two requests for the same instance are therefore serialized; the unique index UX_RSM_Print_First stays as a second line of defence.
USE B1_ReportSecurity;
GO
MERGE RSM.Configuration AS t USING (VALUES
 (N'ReprintRequiresCredential',N'true',N'true = a reprint also needs the user''s reprint/export password (RSM.UserCredentials)'),
 (N'PrintPendingMinutes',N'5',N'A Requested print row older than this is treated as abandoned (marked Failed) and no longer blocks the instance')
) AS s(k,v,d) ON t.ConfigKey=s.k
WHEN NOT MATCHED THEN INSERT(ConfigKey,ConfigValue,Description) VALUES(s.k,s.v,s.d);
GO
-- Returns ONE row: Decision, IsReprint, PrintId.
--   Go            : a 'Requested' row was inserted (PrintId); the caller may now submit the job.
--   DeniedReprint : the instance was already printed and the user has no REPRINT right (a Denied row is written).
--   DeniedCred    : reprint needs the credential and it was not valid (a Denied row is written).
--   Busy          : another print of the same instance is still pending; nothing is written.
--   LockFailed    : the lock could not be taken; nothing is written (fail closed).
-- @CanPrint / @CanReprint come from RSM.usp_CheckPermission, called by the broker just before. @ReprintCredOk is NULL when no password was checked.
CREATE OR ALTER PROCEDURE RSM.usp_BeginPrint
  @CompanyDb NVARCHAR(128), @SapUserCode NVARCHAR(50), @DocCode NVARCHAR(20), @SessionId UNIQUEIDENTIFIER,
  @InstanceKey VARBINARY(32), @CanPrint BIT, @CanReprint BIT, @ReprintCredOk BIT = NULL
AS
BEGIN
  SET NOCOUNT ON; SET XACT_ABORT ON;
  DECLARE @rc INT, @res NVARCHAR(255)=N'RSM.Print.'+CONVERT(NVARCHAR(64),@InstanceKey,2);
  DECLARE @needCred BIT=CASE WHEN ISNULL((SELECT ConfigValue FROM RSM.Configuration WHERE ConfigKey=N'ReprintRequiresCredential'),N'true')=N'true' THEN 1 ELSE 0 END;
  DECLARE @stale INT=ISNULL(TRY_CONVERT(INT,(SELECT ConfigValue FROM RSM.Configuration WHERE ConfigKey=N'PrintPendingMinutes')),5);
  IF @CanPrint IS NULL OR @CanPrint=0
  BEGIN SELECT N'DeniedPrint' AS Decision, CAST(0 AS BIT) AS IsReprint, CAST(NULL AS BIGINT) AS PrintId; RETURN; END

  BEGIN TRAN;
  EXEC @rc = sp_getapplock @Resource=@res, @LockMode=N'Exclusive', @LockOwner=N'Transaction', @LockTimeout=10000;
  IF @rc < 0 BEGIN ROLLBACK; SELECT N'LockFailed' AS Decision, CAST(0 AS BIT) AS IsReprint, CAST(NULL AS BIGINT) AS PrintId; RETURN; END

  UPDATE RSM.PrintHistory SET Result='Failed', Reason=N'Abandoned (no completion recorded)', CompletedUtc=SYSUTCDATETIME()
   WHERE CompanyDb=@CompanyDb AND DocCode=@DocCode AND InstanceKey=@InstanceKey AND Result='Requested' AND RequestedUtc < DATEADD(MINUTE,-@stale,SYSUTCDATETIME());

  IF EXISTS(SELECT 1 FROM RSM.PrintHistory WHERE CompanyDb=@CompanyDb AND DocCode=@DocCode AND InstanceKey=@InstanceKey AND Result='Requested')
  BEGIN ROLLBACK; SELECT N'Busy' AS Decision, CAST(0 AS BIT) AS IsReprint, CAST(NULL AS BIGINT) AS PrintId; RETURN; END

  DECLARE @isRe BIT=CASE WHEN EXISTS(SELECT 1 FROM RSM.PrintHistory WHERE CompanyDb=@CompanyDb AND DocCode=@DocCode AND InstanceKey=@InstanceKey AND Result='Completed') THEN 1 ELSE 0 END;
  DECLARE @id BIGINT;

  IF @isRe=1 AND ISNULL(@CanReprint,0)=0
  BEGIN
    INSERT RSM.PrintHistory(SessionId,CompanyDb,SapUserCode,DocCode,InstanceKey,IsReprint,AuthResult,ReprintAuthOk,Result,Reason,CompletedUtc)
    VALUES(@SessionId,@CompanyDb,@SapUserCode,@DocCode,@InstanceKey,1,'Denied',NULL,'Failed',N'Already printed; no REPRINT right',SYSUTCDATETIME());
    COMMIT; SELECT N'DeniedReprint' AS Decision, CAST(1 AS BIT) AS IsReprint, CAST(NULL AS BIGINT) AS PrintId; RETURN;
  END
  IF @isRe=1 AND @needCred=1 AND ISNULL(@ReprintCredOk,0)=0
  BEGIN
    INSERT RSM.PrintHistory(SessionId,CompanyDb,SapUserCode,DocCode,InstanceKey,IsReprint,AuthResult,ReprintAuthOk,Result,Reason,CompletedUtc)
    VALUES(@SessionId,@CompanyDb,@SapUserCode,@DocCode,@InstanceKey,1,'Denied',0,'Failed',N'Reprint credential missing or wrong',SYSUTCDATETIME());
    COMMIT; SELECT N'DeniedCred' AS Decision, CAST(1 AS BIT) AS IsReprint, CAST(NULL AS BIGINT) AS PrintId; RETURN;
  END

  INSERT RSM.PrintHistory(SessionId,CompanyDb,SapUserCode,DocCode,InstanceKey,IsReprint,AuthResult,ReprintAuthOk,Result)
  VALUES(@SessionId,@CompanyDb,@SapUserCode,@DocCode,@InstanceKey,@isRe,'Allowed',CASE WHEN @isRe=1 THEN @ReprintCredOk ELSE NULL END,'Requested');
  SET @id=SCOPE_IDENTITY();
  COMMIT;
  SELECT N'Go' AS Decision, @isRe AS IsReprint, @id AS PrintId;
END;
GO
-- Read-only: has this instance been printed (a Completed row exists)? Used only to decide whether to ask for the reprint password; usp_BeginPrint decides for real.
CREATE OR ALTER PROCEDURE RSM.usp_PrintState
  @CompanyDb NVARCHAR(128), @DocCode NVARCHAR(20), @InstanceKey VARBINARY(32)
AS
BEGIN
  SET NOCOUNT ON;
  SELECT CASE WHEN EXISTS(SELECT 1 FROM RSM.PrintHistory WHERE CompanyDb=@CompanyDb AND DocCode=@DocCode AND InstanceKey=@InstanceKey AND Result='Completed') THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END AS AlreadyPrinted,
         CASE WHEN ISNULL((SELECT ConfigValue FROM RSM.Configuration WHERE ConfigKey=N'ReprintRequiresCredential'),N'true')=N'true' THEN CAST(1 AS BIT) ELSE CAST(0 AS BIT) END AS ReprintNeedsCredential;
END;
GO
PRINT 'Phase B3 print gate installed.';
