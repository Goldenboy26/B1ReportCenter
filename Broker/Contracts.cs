// B1ReportSecurity.Core: contracts only, no SAP or Crystal references. Targets net48 (or netstandard2.0).
// Hybrid plan: Phase A (native route) uses none of this at runtime. Phases B+ add the broker behind these interfaces.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace B1ReportSecurity.Core
{
    public enum ReportKind { Unknown = 0, Standalone = 1, DocumentLayout = 2 }
    public enum Permission { View, Print, Reprint, Export, DocLayout }
    public enum ExportFormat { Xlsx, Csv, Txt, Tab, Docx, Pdf }
    public enum ProtectionMethod { OfficeEncryption, PdfEncryption, EncryptedZip }

    // Identity is established by the broker, never accepted from the client. See IIdentityVerifier.
    public sealed class VerifiedIdentity { public string CompanyDb, SapUserCode; public bool IsSapSuperUser; public DateTime VerifiedUtc; }

    public sealed class AuthDecision { public bool Allowed; public string Reason; }

    public sealed class ReportCatalogItem { public string DocCode, DocName, TypeCode; public ReportKind Kind; public bool Authorized; }

    public sealed class PrintInstance
    {
        public string CompanyDb, DocCode, ObjectType, DocumentKey;   // DocumentKey = DocEntry for document layouts
        public byte[] ParamFingerprint;                              // standalone reports: SHA-256 of normalized parameters
    }

    public interface IIdentityVerifier            // proves the caller is a logged-in B1 user (see design doc, section 5)
    { Task<VerifiedIdentity> VerifyAsync(string company, string user, string proof); }

    public interface IAuthorizationEngine         // wraps RSM.usp_CheckPermission; default deny
    {
        Task<AuthDecision> CheckAsync(VerifiedIdentity who, string docCode, Permission p);
        Task<bool> IsAdminAsync(VerifiedIdentity who);   // SAP superuser or designated administrator
    }

    public interface IReportCatalog               // RDOC discovery; classifies kind using RSM.DocumentTypeMap + RDOC.TypeCode
    {
        Task<IReadOnlyList<ReportCatalogItem>> ListAsync(VerifiedIdentity who, string search);
        Task SyncAsync(string companyDb);
    }

    public interface IExecutionSessionService
    {
        Task<Guid> BeginAsync(VerifiedIdentity who, string docCode, string objectType, string documentKey, byte[] paramFingerprint);
        Task EndAsync(Guid session, string result, string reason);
    }

    public interface IPrintGate                   // first print vs reprint; completion recorded only after the printer job completes
    {
        Task<AuthDecision> RequestAsync(Guid session, PrintInstance inst, string reprintPasswordOrNull);
        Task ConfirmCompletedAsync(Guid session, PrintInstance inst, bool succeeded, string reason);
    }

    public interface ICredentialService           // PBKDF2 hash, lockout, expiry; passwords never logged
    {
        Task<AuthDecision> ValidateAsync(VerifiedIdentity who, string password);
        Task AssignAsync(VerifiedIdentity admin, string targetUser, string initialPassword);
        Task ResetAsync(VerifiedIdentity admin, string targetUser, string newPassword, string reason);
        Task SetOwnAsync(VerifiedIdentity who, string newPassword);   // the user's OWN chosen report password; the caller must already have proven who the user is
    }

    public interface IFileProtector               // returns bytes of a file that was verified unreadable without the password
    { byte[] Protect(byte[] plain, ExportFormat f, string password, out ProtectionMethod method); bool VerifyLocked(byte[] protectedFile, ExportFormat f); }

    public interface IAuditWriter { Task WriteAsync(string company, string user, string action, string docCode, string docKey, Guid? session, string result, string reason); }
}
