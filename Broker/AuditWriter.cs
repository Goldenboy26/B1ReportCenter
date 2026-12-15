using System;
using System.Threading.Tasks;
using B1ReportSecurity.Core;

namespace B1ReportSecurity.Broker
{
    // Writes through RSM.usp_AppendAudit (hash chain). Never pass passwords or report data in 'reason'.
    // Throws if the audit database is unreachable: callers on security-sensitive paths must fail closed.
    internal sealed class AuditWriter : IAuditWriter
    {
        private readonly SqlDb _db;
        public AuditWriter(SqlDb db) { _db = db; }

        public Task WriteAsync(string company, string user, string action, string docCode, string docKey, Guid? session, string result, string reason)
        {
            if (reason != null && reason.Length > 300) reason = reason.Substring(0, 300);
            return _db.ProcAsync("RSM.usp_AppendAudit",
                SqlDb.P("@CompanyDb", company), SqlDb.P("@SapUserCode", user), SqlDb.P("@Action", action), SqlDb.P("@DocCode", docCode),
                SqlDb.P("@DocumentKey", docKey), SqlDb.P("@SessionId", session.HasValue ? (object)session.Value : null),
                SqlDb.P("@Result", result), SqlDb.P("@Reason", reason));
        }
    }
}
