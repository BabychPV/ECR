// tests/Ecr.TestKit/PendingSchema.cs
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.TestKit;

/// <summary>
/// TODO(LC01) TEMPORARY: a table the code already reads and that has no migration yet. The fixture creates it right after the
/// migrations. The commit that generates LC01 deletes this file and its call, and <c>ExcludeFromMigrations</c> in
/// <c>ApprovedLateColumnConfiguration</c>.
/// </summary>
internal static class PendingSchema
{
    /// <summary>What LC01 has to create, word for word.</summary>
    private const string LateColumns = """
        IF OBJECT_ID(N'wf.ApprovedLateColumn', N'U') IS NULL
        CREATE TABLE wf.ApprovedLateColumn
        (
            ApprovalStateId bigint NOT NULL,
            ColumnDefId     int    NOT NULL,
            CONSTRAINT PK_ApprovedLateColumn PRIMARY KEY (ApprovalStateId, ColumnDefId),
            CONSTRAINT FK_ApprLateColumn_State FOREIGN KEY (ApprovalStateId) REFERENCES wf.ApprovalState (Id)
        );
        """;

    /// <summary>Creates what is missing.</summary>
    /// <param name="db">Context on a database with all migrations.</param>
    public static Task CreateAsync(EcrDbContext db) => db.Database.ExecuteSqlRawAsync(LateColumns);
}
