using System.Threading;
using System.Threading.Tasks;
using EtlKit.Common;
using EtlKit.Common.DataFlow;
using EtlKit.ControlFlow;
using EtlKit.DataFlow;
using EtlKit.Primitives;
using EtlKit.TestDatabaseConnectors.Fixtures;

namespace EtlKit.TestDatabaseConnectors.DBMerge
{
    // RSSL-12729: the rows updated by a batch keep their old values when the batch is not written.
    [Collection(nameof(DataFlowSourceDestinationCollection))]
    public class DbMergeFailedBatchTests : DatabaseConnectorsTestBase
    {
        private const string TableName = "DBMergeFailedBatchDestination";
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

        public DbMergeFailedBatchTests(DatabaseSourceDestinationFixture fixture)
            : base(fixture) { }

        public static IEnumerable<object[]> Connections => AllSqlConnections;
        public static IEnumerable<object[]> ConnectionsWithTransactions =>
            AllConnectionsWithoutClickHouse;

        [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
        public class MyMergeRow : MergeableRow
        {
            [IdColumn]
            [ColumnMap("Col1")]
            public long Key { get; set; }

            [ColumnMap("Col2")]
            public string Value
            {
                get => FailOnRead ? throw new InvalidOperationException("Read failed") : _value;
                set => _value = value;
            }

            public bool FailOnRead;
            private string _value;
        }

        [Theory, MemberData(nameof(ConnectionsWithTransactions))]
        public async Task DatabaseRejectsDuplicateKey_RowsOfItsBatchKeepOldValues(
            IConnectionManager connection
        )
        {
            CreateTableWithOldRows(connection);

            var merge = await Merge(connection, Row(4), Row(5), Row(5));

            await Assert.ThrowsAnyAsync<Exception>(() => merge.Completion.WaitAsync(Timeout));
            Assert.Equal(new[] { "1:new", "2:new", "3:new", "4:old" }, ReadTable(connection));
        }

        [Theory, MemberData(nameof(Connections))]
        public async Task RowCannotBeRead_RowsOfItsBatchKeepOldValues(IConnectionManager connection)
        {
            CreateTableWithOldRows(connection);

            var merge = await Merge(
                connection,
                Row(4),
                new MyMergeRow { Key = 5, FailOnRead = true }
            );

            await Assert.ThrowsAnyAsync<Exception>(() => merge.Completion.WaitAsync(Timeout));
            Assert.Equal(new[] { "1:new", "2:new", "3:new", "4:old" }, ReadTable(connection));
        }

        [Theory, MemberData(nameof(ConnectionsWithTransactions))]
        public async Task CallerRollsBackItsTransaction_AllRowsKeepOldValues(
            IConnectionManager connection
        )
        {
            CreateTableWithOldRows(connection);
            using var callerConnection = connection.Clone();
            callerConnection.BeginTransaction();

            var merge = await Merge(callerConnection, Row(4));
            await merge.Completion.WaitAsync(Timeout);
            callerConnection.RollbackTransaction();

            Assert.Equal(new[] { "1:old", "2:old", "3:old", "4:old" }, ReadTable(connection));
        }

        private static MyMergeRow Row(int key) => new() { Key = key, Value = "new" };

        private static async Task<DbMerge<MyMergeRow>> Merge(
            IConnectionManager connection,
            params MyMergeRow[] secondBatch
        )
        {
            var source = new MemorySource<MyMergeRow>(
                new[] { Row(1), Row(2), Row(3) }.Concat(secondBatch).ToArray()
            );
            var merge = new DbMerge<MyMergeRow>(connection, TableName, batchSize: 3);
            source.LinkTo(merge);
            await source.ExecuteAsync(CancellationToken.None);
            return merge;
        }

        private static void CreateTableWithOldRows(IConnectionManager connection)
        {
            var table = new TwoColumnsTableFixture(connection, TableName, withPk: true);
            for (var key = 1; key <= 4; key++)
                SqlTask.ExecuteNonQuery(
                    connection,
                    "Insert old row",
                    $"INSERT INTO {table.TN.QuotedFullName} VALUES({key},'old')"
                );
        }

        private static List<string> ReadTable(IConnectionManager connection)
        {
            var rows = new List<string>();
            object key = null;
            var (qb, qe) = (connection.QB, connection.QE);
            var table = new ObjectNameDescriptor(TableName, qb, qe);
            SqlTask.ExecuteReader(
                connection,
                "Read rows",
                $"SELECT {qb}Col1{qe}, {qb}Col2{qe} FROM {table.QuotedFullName} ORDER BY {qb}Col1{qe}",
                value => key = value,
                value => rows.Add($"{key}:{value}")
            );
            return rows;
        }
    }
}
