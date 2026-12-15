-- Phase B1 additions. Rerunnable. Run in B1_ReportSecurity AFTER 01_B1_ReportSecurity_Create.sql.
-- usp_ListAuthorizedReports MUST mirror the VIEW logic of RSM.usp_CheckPermission (default deny, same scope rule).
-- It exists so the catalog can be listed in one query without writing one 'AccessDenied' audit row per hidden report.
USE B1_ReportSecurity;
GO
CREATE OR ALTER PROCEDURE RSM.usp_ListAuthorizedReports
  @CompanyDb NVARCHAR(128), @SapUserCode NVARCHAR(50), @IsSapSuperUser BIT, @Search NVARCHAR(100) = NULL
AS
BEGIN
  SET NOCOUNT ON;
  DECLARE @scope NVARCHAR(20)=ISNULL((SELECT ConfigValue FROM RSM.Configuration WHERE ConfigKey=N'PermissionScope'),N'Company');
  DECLARE @co NVARCHAR(128)=CASE WHEN @scope=N'Shared' THEN N'*' ELSE @CompanyDb END;
  DECLARE @registered BIT=CASE WHEN EXISTS(SELECT 1 FROM RSM.Users WHERE CompanyDb=@CompanyDb AND SapUserCode=@SapUserCode AND IsActive=1) THEN 1 ELSE 0 END;
  DECLARE @admin BIT=CASE WHEN @IsSapSuperUser=1 OR EXISTS(SELECT 1 FROM RSM.Administrators WHERE SapUserCode=@SapUserCode AND IsActive=1 AND CompanyDb IN(@CompanyDb,N'*')) THEN 1 ELSE 0 END;
  IF @registered=0 AND @IsSapSuperUser=0 BEGIN SELECT TOP 0 DocCode,DocName,TypeCode,ReportKind FROM RSM.Reports; RETURN; END
  SELECT r.DocCode,r.DocName,r.TypeCode,r.ReportKind
  FROM RSM.Reports r
  WHERE r.CompanyDb=@CompanyDb AND r.IsActive=1
    AND (@Search IS NULL OR r.DocCode LIKE @Search ESCAPE N'\' OR r.DocName LIKE @Search ESCAPE N'\')
    AND (@admin=1 OR EXISTS(SELECT 1 FROM RSM.UserReportPermissions p
         WHERE p.CompanyDb=@co AND p.SapUserCode=@SapUserCode AND p.DocCode=r.DocCode AND p.IsActive=1 AND p.CanView=1))
  ORDER BY r.DocCode;
END;
GO
PRINT 'B1 additions created.';
