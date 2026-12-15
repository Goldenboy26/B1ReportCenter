using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Threading.Tasks;

namespace B1ReportSecurity.Broker
{
    // Parameterized access only. No SQL text is ever built from user input.
    internal sealed class SqlDb
    {
        private readonly string _cs;
        public SqlDb(string connectionString) { _cs = connectionString; }

        public static SqlParameter P(string name, object value) { return new SqlParameter(name, value ?? DBNull.Value); }

        public async Task<int> ExecAsync(string sql, params SqlParameter[] p)
        {
            using (var c = new SqlConnection(_cs))
            using (var cmd = new SqlCommand(sql, c))
            {
                cmd.Parameters.AddRange(p);
                await c.OpenAsync().ConfigureAwait(false);
                return await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
        }

        public async Task<List<T>> QueryAsync<T>(string sql, Func<SqlDataReader, T> map, params SqlParameter[] p)
        { return await RunAsync(sql, CommandType.Text, map, p).ConfigureAwait(false); }

        public async Task<List<T>> ProcQueryAsync<T>(string proc, Func<SqlDataReader, T> map, params SqlParameter[] p)
        { return await RunAsync(proc, CommandType.StoredProcedure, map, p).ConfigureAwait(false); }

        public async Task ProcAsync(string proc, params SqlParameter[] p)
        {
            using (var c = new SqlConnection(_cs))
            using (var cmd = new SqlCommand(proc, c) { CommandType = CommandType.StoredProcedure })
            {
                cmd.Parameters.AddRange(p);
                await c.OpenAsync().ConfigureAwait(false);
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
        }

        private async Task<List<T>> RunAsync<T>(string text, CommandType type, Func<SqlDataReader, T> map, SqlParameter[] p)
        {
            var list = new List<T>();
            using (var c = new SqlConnection(_cs))
            using (var cmd = new SqlCommand(text, c) { CommandType = type })
            {
                cmd.Parameters.AddRange(p);
                await c.OpenAsync().ConfigureAwait(false);
                using (var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false))
                    while (await r.ReadAsync().ConfigureAwait(false)) list.Add(map(r));
            }
            return list;
        }
    }
}
