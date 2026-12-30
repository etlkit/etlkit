using System.Threading;
using System.Threading.Tasks;
using EtlKit.Common.DataFlow;
using EtlKit.ControlFlow;
using EtlKit.DataFlow;
using EtlKit.Primitives;
using EtlKit.TestDatabaseConnectors.Fixtures;

namespace EtlKit.TestDatabaseConnectors.DBMerge
{
    // RSSL-12721: a merge that fails keeps the rows it has not received and passes its error on.
    [Collection(nameof(DataFlowSourceDestinationCollection))]
    public class DbMergeFailureTests : DatabaseConnectorsTestBase
    {
        private const string TableName = "DBMergeFailureDestination";
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

        public DbMergeFailureTests(DatabaseSourceDestinationFixture fixture)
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
            public string Value
            {
                get => FailOnRead ? throw new InvalidOperationException("Write failed") : _value;
                set => _value = value;
            }

            [DeleteColumn(true)]
            public bool IsDeleted { get; set; }

            public bool FailOnRead;
            private string _value;
        }

        [Theory, MemberData(nameof(Connections))]
        public async Task InputFails_MissingRowsStayAndOutputFails(IConnectionManager connection)
        {
            //Arrange
            new TwoColumnsTableFixture(connection, TableName).InsertTestDataSet3();
            var source = new MemorySource<MyMergeRow>(new[] { Row(1), Row(2) });
            var failing = new RowTransformation<MyMergeRow, MyMergeRow>(row =>
                row.Key == 2 ? throw new InvalidOperationException("Input failed") : row
            );
            var merge = new DbMerge<MyMergeRow>(connection, TableName);
            var output = new MemoryDestination<MyMergeRow>();
            source.LinkTo(failing);
            failing.LinkTo(merge);
            merge.LinkTo(output);

            //Act
            await source.ExecuteAsync(CancellationToken.None);

            //Assert
            await AssertFailedWithoutDeletions(connection, merge, output, "Input failed");
        }

        [Theory, MemberData(nameof(Connections))]
        public async Task WriteFails_MissingRowsStayAndOutputFails(IConnectionManager connection)
        {
            //Arrange
            new TwoColumnsTableFixture(connection, TableName).InsertTestDataSet3();
            var source = new MemorySource<MyMergeRow>(
                new[]
                {
                    Row(1),
                    new MyMergeRow { Key = 3, FailOnRead = true },
                }
            );
            var merge = new DbMerge<MyMergeRow>(connection, TableName);
            var output = new MemoryDestination<MyMergeRow>();
            source.LinkTo(merge);
            merge.LinkTo(output);

            //Act
            await source.ExecuteAsync(CancellationToken.None);

            //Assert
            await AssertFailedWithoutDeletions(connection, merge, output, "Write failed");
        }

        // RSSL-12686
        [Theory, MemberData(nameof(Connections))]
        public async Task WriteFails_OtherTargetOfTheSameSourceFailsWithItsError(
            IConnectionManager connection
        )
        {
            _ = new TwoColumnsTableFixture(connection, TableName);
            var merge = new DbMerge<MyMergeRow>(connection, TableName, batchSize: 1);
            var otherTarget = new MemoryDestination<MyMergeRow>();
            var source = new MemorySource<MyMergeRow>(RowsUntil(otherTarget.Completion));
            source.LinkTo(merge, row => row.FailOnRead);
            source.LinkTo(otherTarget, row => !row.FailOnRead);

            await source.ExecuteAsync(CancellationToken.None);

            var error = await Assert.ThrowsAnyAsync<Exception>(
                () => otherTarget.Completion.WaitAsync(Timeout)
            );
            Assert.Contains("Write failed", error.GetBaseException().ToString());
        }

        private static IEnumerable<MyMergeRow> RowsUntil(Task completion)
        {
            var deadline = DateTime.UtcNow + Timeout;
            for (var key = 1; !completion.IsCompleted && DateTime.UtcNow < deadline; key++)
            {
                yield return new MyMergeRow { Key = key, FailOnRead = key % 2 == 0 };
                Thread.Sleep(1);
            }
        }

        [Theory, MemberData(nameof(Connections))]
        public async Task SecondBatchFails_DeltaTableHasOnlyRowsOfFirstBatch(
            IConnectionManager connection
        )
        {
            var merge = await MergeWithFailingSecondBatch(connection, DeltaMode.Full, Row(1));

            Assert.Equal(
                new (long, ChangeAction?)[] { (1, ChangeAction.Exists), (5, ChangeAction.Insert) },
                merge.DeltaTable.Select(row => (row.Key, row.ChangeAction))
            );
        }

        [Theory, MemberData(nameof(Connections))]
        public async Task SecondBatchFailsInDeltaMode_DeltaTableHasRowsDeletedByFirstBatch(
            IConnectionManager connection
        )
        {
            var merge = await MergeWithFailingSecondBatch(
                connection,
                DeltaMode.Delta,
                new MyMergeRow { Key = 1, IsDeleted = true }
            );

            Assert.Equal(
                new (long, ChangeAction?)[] { (5, ChangeAction.Insert), (1, ChangeAction.Delete) },
                merge.DeltaTable.Select(row => (row.Key, row.ChangeAction))
            );
        }

        private static async Task<DbMerge<MyMergeRow>> MergeWithFailingSecondBatch(
            IConnectionManager connection,
            DeltaMode deltaMode,
            MyMergeRow firstRow
        )
        {
            new TwoColumnsTableFixture(connection, TableName).InsertTestDataSet3();
            var source = new MemorySource<MyMergeRow>(
                new[]
                {
                    firstRow,
                    Row(5),
                    Row(6),
                    new MyMergeRow { Key = 7, FailOnRead = true },
                }
            );
            var merge = new DbMerge<MyMergeRow>(connection, TableName, batchSize: 2)
            {
                DeltaMode = deltaMode,
            };
            source.LinkTo(merge);

            await source.ExecuteAsync(CancellationToken.None);

            await Assert.ThrowsAnyAsync<Exception>(() => merge.Completion.WaitAsync(Timeout));
            return merge;
        }

        private static MyMergeRow Row(int key) => new() { Key = key, Value = $"Test{key}" };

        private static async Task AssertFailedWithoutDeletions(
            IConnectionManager connection,
            DbMerge<MyMergeRow> merge,
            MemoryDestination<MyMergeRow> output,
            string error
        )
        {
            var mergeError = await Assert.ThrowsAnyAsync<Exception>(
                () => merge.Completion.WaitAsync(Timeout)
            );
            Assert.Contains(error, mergeError.GetBaseException().ToString());
            Assert.Equal(4, RowCountTask.Count(connection, TableName));
            Assert.DoesNotContain(merge.DeltaTable, row => row.ChangeAction == ChangeAction.Delete);

            var outputError = await Assert.ThrowsAnyAsync<Exception>(
                () => output.Completion.WaitAsync(Timeout)
            );
            Assert.Contains(error, outputError.GetBaseException().ToString());
        }
    }
}
