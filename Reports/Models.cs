using System.Collections.Generic;

namespace Reports
{
    internal sealed class UserContext
    {
        public string UserCode;
        public int UserSign;
        public bool IsSuperUser;
    }

    // One row of RDOC. Meta holds whichever optional columns this database really has (Author, Notes, TypeCode, Status, ...).
    internal sealed class ReportInfo
    {
        public string Code, Name;
        public Dictionary<string, string> Meta = new Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase);

        public string Get(string key) { string v; return Meta.TryGetValue(key, out v) ? v : ""; }
    }
}
