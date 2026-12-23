using System.Data;
using Microsoft.Data.SqlClient;

namespace ICD.Engine.Infrastructure.Persistence;

internal static class SqlBulkHelper
{
    public static async Task BulkInsertAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string destinationTable,
        DataTable table,
        CancellationToken ct)
    {
        if (table.Rows.Count == 0) return;

        using var bulk = new SqlBulkCopy(connection, SqlBulkCopyOptions.TableLock, transaction)
        {
            DestinationTableName = destinationTable,
            BatchSize = 10000,
            BulkCopyTimeout = 180
        };

        foreach (DataColumn col in table.Columns)
        {
            bulk.ColumnMappings.Add(col.ColumnName, col.ColumnName);
        }

        await bulk.WriteToServerAsync(table, ct);
    }
}
