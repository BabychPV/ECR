namespace Ecr.Api.Tests;

/// <summary>
/// Bindings whose ids have equal sums of squares: the asked one gets the id 5k; two further ones, switched off, of a methodology the table has
/// anyway, get 3k and 4k. Off with the first and on with the two others is a change that such a sum does not see (25 = 9 + 16).
/// </summary>
internal static class SquareSumBindings
{
    /// <summary>Parameters: <c>@table</c>, <c>@output</c> (the output of the binding that gets the id 5k).</summary>
    public const string ArrangeSql = """
        DECLARE @k int = (SELECT MAX(Id) FROM cfg.CalculationBinding) + 1, @column int, @methodology int;
        SELECT @column = ColumnDefId, @methodology = MethodologyId
          FROM cfg.CalculationBinding WHERE TableDefId = @table AND OutputCode = @output;
        DELETE FROM cfg.CalculationBinding WHERE TableDefId = @table AND OutputCode = @output;
        IF @@ROWCOUNT <> 1 THROW 50000, N'no binding', 1;
        SET IDENTITY_INSERT cfg.CalculationBinding ON;
        INSERT INTO cfg.CalculationBinding (Id, TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson, IsActive)
        VALUES (5 * @k, @table, @column, @methodology, @output, N'{}', 1);
        INSERT INTO cfg.CalculationBinding (Id, TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson, IsActive)
        SELECT v.Times * @k, b.TableDefId, b.ColumnDefId, b.MethodologyId, v.Code, N'{}', 0
          FROM (SELECT TOP (1) * FROM cfg.CalculationBinding WHERE TableDefId = @table AND Id < @k ORDER BY Id) AS b
         CROSS JOIN (VALUES (3, N'SQ3'), (4, N'SQ4')) AS v (Times, Code);
        IF @@ROWCOUNT <> 2 THROW 50000, N'no other binding', 1;
        SET IDENTITY_INSERT cfg.CalculationBinding OFF;
        """;

    /// <summary>The change itself; the same parameters.</summary>
    public const string SwitchSql = """
        UPDATE cfg.CalculationBinding SET IsActive = CASE WHEN OutputCode = @output THEN 0 ELSE 1 END
         WHERE TableDefId = @table AND OutputCode IN (@output, N'SQ3', N'SQ4');
        IF @@ROWCOUNT <> 3 THROW 50000, N'not the three bindings', 1;
        """;
}
