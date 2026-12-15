using System;
using System.Data.SqlClient;
using System.Threading.Tasks;

namespace B1ReportSecurity.Broker
{
    // Reads RDOC.Template. Server side only: the bytes never leave the broker process except as a temp file for Crystal (see CrystalRenderer).
    // Needs SELECT on RDOC for the broker's read login. ASSUMPTION to confirm with Phase 0: Template holds the raw .rpt bytes (varbinary/image).
    internal sealed class TemplateStore
    {
        public async Task<byte[]> ReadAsync(string company, string docCode)
        {
            if (!Settings.AllowedCompanies.Contains(company ?? "")) return null;
            var b = new SqlConnectionStringBuilder(Settings.B1DbConnectionTemplate) { InitialCatalog = company };
            using (var c = new SqlConnection(b.ConnectionString))
            using (var cmd = new SqlCommand("SELECT [Template] FROM [RDOC] WHERE [DocCode] = @c", c))
            {
                cmd.Parameters.AddWithValue("@c", docCode);
                await c.OpenAsync().ConfigureAwait(false);
                return (await cmd.ExecuteScalarAsync().ConfigureAwait(false)) as byte[];
            }
        }

        // .rpt files are OLE2 compound documents (D0 CF 11 E0 A1 B1 1A E1). A mismatch means the column is not what we assume.
        public static bool LooksLikeRpt(byte[] t)
        {
            if (t == null || t.Length < 8) return false;
            byte[] m = { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 };
            for (int i = 0; i < 8; i++) if (t[i] != m[i]) return false;
            return true;
        }
    }
}
