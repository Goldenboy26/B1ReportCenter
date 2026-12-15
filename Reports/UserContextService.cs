using System;

namespace Reports
{
    // Who is logged in: taken from the B1 connection, never typed.
    internal sealed class UserContextService
    {
        private readonly SAPbobsCOM.Company _co;

        public UserContextService(SAPbobsCOM.Company co) { _co = co; }

        public UserContext Current()
        {
            var u = new UserContext { UserCode = _co.UserName, UserSign = _co.UserSignature };
            try
            {
                var rows = B1Sql.Query(_co, "SELECT " + B1Sql.Q(_co, "SUPERUSER") + " FROM " + B1Sql.Q(_co, "OUSR") +
                                            " WHERE " + B1Sql.Q(_co, "USER_CODE") + " = " + B1Sql.Lit(u.UserCode));
                u.IsSuperUser = rows.Count == 1 && B1Sql.Str(rows[0]["SUPERUSER"]) == "Y";
            }
            catch (Exception ex) { Diag.Log("superuser flag not read (treated as not superuser): " + ex.Message); }
            return u;
        }
    }
}
