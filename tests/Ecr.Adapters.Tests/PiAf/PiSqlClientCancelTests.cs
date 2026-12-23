using System.Collections;
using System.Data;
using System.Data.Common;
using Ecr.Adapters.PiAf;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Adapters.Tests.PiAf;

/// <summary>
/// ✎ debts-1216-pi (live 16.12, потік 16: запит, що не вклався в тайм-аут шматка, жив на AF до ~550 с): скасування читання
/// таблиці (тайм-аут шматка синку) зупиняє команду драйвера (SQLCancel) і тоді, коли драйвер висить у читанні рядків, а
/// результат закривається до повернення. Драйвер-підробка: <c>Read</c> висить, доки команду не скасовано.
/// </summary>
public sealed class PiSqlClientCancelTests
{
    /// <remarks>Мутація: без реєстрації скасування на команду — читання висить (тест — тайм-аут 10 с), Cancel не викликано.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Скасування_під_час_читання_рядків_скасовує_команду_і_закриває_результат()
    {
        var command = new SlowCommand();
        using var cts = new CancellationTokenSource();

        // Синхронний «драйвер» блокує потік, як ODBC: читання — на потоці пулу, як у синку.
        var read = Task.Run(() => PiSqlClientDataSource.ReadCancellableAsync(
            command, () => Task.FromResult<DbDataReader>(command.Reader), 100, cts.Token));
        Assert.True(command.Reader.Blocked.Wait(TimeSpan.FromSeconds(10)), "reader never reached the blocking row");

        await cts.CancelAsync();

        var error = await Record.ExceptionAsync(() => read.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.IsNotType<TimeoutException>(error);
        Assert.Equal(1, command.Cancels);
        Assert.True(command.Reader.Disposed, "reader not closed after cancel");
    }

    /// <summary>
    /// A driver that ends the rows of a cancelled command without an error gives a part of the table: the read fails, or the sync would
    /// take the missing events as deleted in the source.
    /// </summary>
    /// <remarks>Mutation: without the look at the token after the rows - a table of one row comes back.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "fx-flaky-subject-sync-timeout")]
    public async Task Rows_that_end_because_of_the_cancellation_are_not_the_table()
    {
        var command = new SlowCommand();
        command.Reader.EndsQuietly = true;
        using var cts = new CancellationTokenSource();
        var read = Task.Run(() => PiSqlClientDataSource.ReadCancellableAsync(
            command, () => Task.FromResult<DbDataReader>(command.Reader), 100, cts.Token));
        Assert.True(command.Reader.Blocked.Wait(TimeSpan.FromSeconds(30)), "reader never reached the blocking row");

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(1, command.Cancels);
    }

    /// <summary>Команда-підробка: <see cref="Cancel"/> відпускає читання, що висить.</summary>
    private sealed class SlowCommand : DbCommand
    {
        private int cancels;

        public SlowReader Reader { get; } = new();

        public int Cancels => Volatile.Read(ref cancels);

        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string CommandText { get; set; } = string.Empty;

        public override int CommandTimeout { get; set; } = 300;

        public override CommandType CommandType { get; set; }

        public override bool DesignTimeVisible { get; set; }

        public override UpdateRowSource UpdatedRowSource { get; set; }

        protected override DbConnection? DbConnection { get; set; }

        protected override DbParameterCollection DbParameterCollection => throw new NotSupportedException();

        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel()
        {
            Interlocked.Increment(ref cancels);
            Reader.Release.Set();
        }

        public override int ExecuteNonQuery() => throw new NotSupportedException();

        public override object? ExecuteScalar() => throw new NotSupportedException();

        public override void Prepare()
        {
        }

        protected override DbParameter CreateDbParameter() => throw new NotSupportedException();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => Reader;
    }

    /// <summary>Результат-підробка: перший рядок одразу, другий — висить до скасування команди, далі — відмова драйвера.</summary>
    private sealed class SlowReader : DbDataReader
    {
        private int row;

        public ManualResetEventSlim Blocked { get; } = new();

        public ManualResetEventSlim Release { get; } = new();

        /// <summary>After the cancellation the driver says "no more rows" instead of an error.</summary>
        public bool EndsQuietly { get; set; }

        public bool Disposed { get; private set; }

        public override int FieldCount => 1;

        public override bool HasRows => true;

        public override bool IsClosed => Disposed;

        public override int RecordsAffected => -1;

        public override int Depth => 0;

        public override object this[int ordinal] => GetValue(ordinal);

        public override object this[string name] => GetValue(0);

        public override bool Read()
        {
            if (++row == 1)
            {
                return true;
            }

            Blocked.Set();
            Release.Wait();
            return EndsQuietly ? false : throw new InvalidOperationException("Operation canceled (fake driver).");
        }

        public override string GetName(int ordinal) => "V";

        public override int GetValues(object[] values)
        {
            values[0] = row;
            return 1;
        }

        public override object GetValue(int ordinal) => row;

        public override bool NextResult() => false;

        public override bool GetBoolean(int ordinal) => throw new NotSupportedException();

        public override byte GetByte(int ordinal) => throw new NotSupportedException();

        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();

        public override char GetChar(int ordinal) => throw new NotSupportedException();

        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();

        public override string GetDataTypeName(int ordinal) => "int";

        public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();

        public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();

        public override double GetDouble(int ordinal) => throw new NotSupportedException();

        public override IEnumerator GetEnumerator() => throw new NotSupportedException();

        public override Type GetFieldType(int ordinal) => typeof(int);

        public override float GetFloat(int ordinal) => throw new NotSupportedException();

        public override Guid GetGuid(int ordinal) => throw new NotSupportedException();

        public override short GetInt16(int ordinal) => throw new NotSupportedException();

        public override int GetInt32(int ordinal) => row;

        public override long GetInt64(int ordinal) => throw new NotSupportedException();

        public override int GetOrdinal(string name) => 0;

        public override string GetString(int ordinal) => throw new NotSupportedException();

        public override bool IsDBNull(int ordinal) => false;

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            if (disposing)
            {
                Blocked.Dispose();
                Release.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
