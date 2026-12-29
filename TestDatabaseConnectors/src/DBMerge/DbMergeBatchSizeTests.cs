using System.Threading;
using System.Threading.Tasks;
using EtlKit.Common.DataFlow;
using EtlKit.ControlFlow;
using EtlKit.DataFlow;
using EtlKit.Primitives;
using EtlKit.TestDatabaseConnectors.Fixtures;

namespace EtlKit.TestDatabaseConnectors.DBMerge
{
    // RSSL-12722: a batch size set after the table name applies, and every row is written.
    [Collection(nameof(DataFlowSourceDestinationCollection))]
    public class DbMergeBatchSizeTests : DatabaseConnectorsTestBase
    {
        private const string TableName = "DBMergeBatchSizeDestination";
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

        public DbMergeBatchSizeTests(DatabaseSourceDestinationFixture fixture)
            : base(fixture) { }

        public static IEnumerable<object[]> Connections => AllSqlConnections;

        [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
        public class MyMergeRow : MergeableRow
        {
            [IdColumn]
            [ColumnMap("Col1")]
            public long Key { get; set; }

            [CompareColumn]
            [ColumnMap("Col2")]
            public string Value { get; set; }
        }

        [Theory, MemberData(nameof(Connections))]
        public async Task BatchSizeSetAfterTableName_EveryRowIsWrittenAndSentOn(
            IConnectionManager connection
        )
        {
            //Arrange
            _ = new TwoColumnsTableFixture(connection, TableName);
            var source = new MemorySource<MyMergeRow>(
                Enumerable.Range(1, 5).Select(i => new MyMergeRow { Key = i, Value = $"Test{i}" })
            );
            var merge = new DbMerge<MyMergeRow>(connection, TableName);
            var output = new MemoryDestination<MyMergeRow>();
            source.LinkTo(merge);
            merge.LinkTo(output);
            merge.BatchSize = 2;

            //Act
            await source.ExecuteAsync(CancellationToken.None);
            await merge.Completion.WaitAsync(Timeout);
            await output.Completion.WaitAsync(Timeout);

            //Assert
            Assert.Equal(5, RowCountTask.Count(connection, TableName));
            Assert.Equal(new long[] { 1, 2, 3, 4, 5 }, output.Data.Select(row => row.Key));
        }
    }
}
