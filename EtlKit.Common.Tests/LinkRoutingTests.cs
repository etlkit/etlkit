using EtlKit.Common.DataFlow;
using EtlKit.DataFlow;
using EtlKit.Primitives;
using Xunit;

namespace EtlKit.Common.Tests;

/// <summary>
/// A component gives each row to the first link whose predicate the row matches, and a row that
/// cannot be delivered fails the flow.
/// </summary>
public class LinkRoutingTests
{
    private const int RowCount = 20_000;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    // RSSL-12686: a row batch transformation holds a bounded number of rows while it processes a
    // batch and postpones the rest; the postponed rows must not go to a later link.
    [Fact]
    public async Task FirstMatchingTargetIsBusy_RowsWaitForIt()
    {
        var source = new MemorySource<int>(Enumerable.Range(0, RowCount));
        var busy = new SlowBatchTransformation { BatchSize = 100 };
        var even = new MemoryDestination<int>();
        var byThree = new MemoryDestination<int>();
        var rest = new MemoryDestination<int>();
        source.LinkTo(busy, row => row % 2 == 0);
        source.LinkTo(byThree, row => row % 3 == 0);
        source.LinkTo(rest);
        busy.LinkTo(even);

        source.Execute();
        await even.Completion.WaitAsync(Timeout);
        await byThree.Completion.WaitAsync(Timeout);
        await rest.Completion.WaitAsync(Timeout);

        var all = Enumerable.Range(0, RowCount).ToList();
        Assert.Equal(all.Where(row => row % 2 == 0), even.Data);
        Assert.Equal(all.Where(row => row % 2 != 0 && row % 3 == 0), byThree.Data);
        Assert.Equal(all.Where(row => row % 2 != 0 && row % 3 != 0), rest.Data);
    }

    // RSSL-12686
    [Fact]
    public async Task OneTargetFails_OtherTargetOfTheSameSourceFailsWithItsError()
    {
        var source = new MemorySource<int>(Enumerable.Range(0, RowCount));
        var failing = new FailingBatchDestination { BatchSize = 100 };
        var healthy = new MemoryDestination<int>();
        source.LinkTo(failing, row => row % 2 == 0);
        source.LinkTo(healthy, row => row % 2 != 0);

        source.Execute();

        await AssertFailsWith(FailingBatchDestination.ErrorMessage, healthy.Completion);
        await AssertFailsWith(FailingBatchDestination.ErrorMessage, failing.Completion);
    }

    // The failure of one multicast output passes through the multicast to its other outputs.
    [Fact]
    public async Task OneTargetOfMulticastFails_OtherTargetFailsWithItsError()
    {
        var multicast = new Multicast<Row>();
        var failing = new FailingBatchDestination<Row> { BatchSize = 1 };
        var healthy = new MemoryDestination<Row>();
        var source = new MemorySource<Row>(RowsUntil(healthy.Completion));
        source.LinkTo(multicast);
        multicast.LinkTo(failing);
        multicast.LinkTo(healthy);

        source.Execute();

        await AssertFailsWith(FailingBatchDestination.ErrorMessage, healthy.Completion);
    }

    // RSSL-12686
    [Fact]
    public async Task CrossJoinFuncFails_OtherTargetOfPassingSourceFailsWithItsError()
    {
        var crossJoin = new CrossJoin<Row, Row, Row>(
            (_, _) => throw new InvalidOperationException("Join failed.")
        );
        crossJoin.LinkTo(new MemoryDestination<Row>());

        await AssertFailsWith("Join failed.", RunNextToPassingInputOf(crossJoin));
    }

    // RSSL-12686
    [Fact]
    public async Task TargetOfCrossJoinFails_OtherTargetOfPassingSourceFailsWithItsError()
    {
        var crossJoin = new CrossJoin<Row, Row, Row>((_, passing) => passing);
        crossJoin.LinkTo(new FailingBatchDestination<Row> { BatchSize = 1 });

        await AssertFailsWith(
            FailingBatchDestination.ErrorMessage,
            RunNextToPassingInputOf(crossJoin)
        );
    }

    // RSSL-12686
    [Fact]
    public async Task RowMatchesNoLink_EveryTargetFailsWithTheCause()
    {
        var source = new MemorySource<int>(Enumerable.Range(-1, 3));
        var positive = new MemoryDestination<int>();
        var negative = new MemoryDestination<int>();
        source.LinkTo(positive, row => row > 0);
        source.LinkTo(negative, row => row < 0);

        source.Execute();

        var cause = $"A row of {source.TaskName} matched no link.";
        await AssertFailsWith(cause, positive.Completion);
        await AssertFailsWith(cause, negative.Completion);
    }

    // RSSL-12686
    [Fact]
    public async Task TransformationCleanUpFails_TargetFailsWithItsError()
    {
        var source = new MemorySource<int>(Enumerable.Range(0, 3));
        var transformation = new CleanUpTransformation(
            () => throw new InvalidOperationException("Clean-up failed.")
        );
        var destination = new MemoryDestination<int>();
        source.LinkTo(transformation);
        transformation.LinkTo(destination);

        source.Execute();

        await AssertFailsWith("Clean-up failed.", destination.Completion);
    }

    // RSSL-12686
    [Fact]
    public async Task TransformationCleanUpIsRunning_TargetWaitsForIt()
    {
        using var finishCleanUp = new ManualResetEventSlim();
        var source = new MemorySource<int>(Enumerable.Range(0, 3));
        var transformation = new CleanUpTransformation(() => finishCleanUp.Wait(Timeout));
        var destination = new MemoryDestination<int>();
        source.LinkTo(transformation);
        transformation.LinkTo(destination);

        source.Execute();
        var completedDuringCleanUp =
            await Task.WhenAny(destination.Completion, Task.Delay(300)) == destination.Completion;
        finishCleanUp.Set();
        await destination.Completion.WaitAsync(Timeout);

        Assert.False(completedDuringCleanUp);
        Assert.Equal(Enumerable.Range(0, 3), destination.Data);
    }

    // RSSL-12686: a row that matches none of the links added so far cannot wait for the next one.
    [Fact]
    public async Task LinkIsAddedAfterFirstRow_LinkToThrowsAndExistingLinkGetsItsRows()
    {
        using var firstRowOffered = new ManualResetEventSlim();
        var source = new MemorySource<int>(Enumerable.Range(0, 3));
        var linkedInTime = new MemoryDestination<int>();
        var late = new MemoryDestination<int>();
        source.LinkTo(
            linkedInTime,
            _ =>
            {
                firstRowOffered.Set();
                return true;
            }
        );

        source.Execute();
        Assert.True(firstRowOffered.Wait(Timeout));
        var error = Assert.Throws<InvalidOperationException>(() => source.LinkTo(late));
        await linkedInTime.Completion.WaitAsync(Timeout);

        Assert.StartsWith($"{source.TaskName} has already started", error.Message);
        Assert.Equal(Enumerable.Range(0, 3), linkedInTime.Data);
    }

    // RSSL-12686: the rows already wait in the source, so they are routed as soon as the target is
    // linked; the rows to discard must be known by then.
    [Fact]
    public async Task OnlyLinkIsAddedAfterExecute_RowsAreKeptAndDiscarded()
    {
        var source = new MemorySource<int>(Enumerable.Range(0, RowCount));
        var destination = new SlowLinkDestination();

        source.Execute();
        source.LinkTo(destination, row => row % 2 == 0, row => row % 2 != 0);
        await destination.Completion.WaitAsync(Timeout);

        Assert.Equal(Enumerable.Range(0, RowCount).Where(row => row % 2 == 0), destination.Data);
    }

    public static TheoryData<IDataFlowLinkSource<Row>> LinkSources =>
        new() { new MemorySource<Row>(), new Multicast<Row>() };

    // RSSL-12686: a link without a predicate takes every row, so a null predicate must not turn
    // into one.
    [Theory]
    [MemberData(nameof(LinkSources))]
    public void PredicateIsNull_LinkToThrows(IDataFlowLinkSource<Row> source)
    {
        var target = new MemoryDestination<Row>();

        Assert.Throws<ArgumentNullException>("predicate", () => source.LinkTo(target, null));
        Assert.Throws<ArgumentNullException>(
            "rowsToKeep",
            () => source.LinkTo(target, null, _ => true)
        );
        Assert.Throws<ArgumentNullException>(
            "rowsIntoVoid",
            () => source.LinkTo(target, _ => true, null)
        );
        Assert.Throws<ArgumentNullException>("predicate", () => source.LinkTo<Row>(target, null));
        Assert.Throws<ArgumentNullException>(
            "rowsToKeep",
            () => source.LinkTo<Row>(target, null, _ => true)
        );
        Assert.Throws<ArgumentNullException>(
            "rowsIntoVoid",
            () => source.LinkTo<Row>(target, _ => true, null)
        );
    }

    private static async Task AssertFailsWith(string message, Task completion)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => completion.WaitAsync(Timeout));
        Assert.StartsWith(message, error.GetBaseException().Message);
    }

    /// <summary>
    /// Sends rows to the passing input of <paramref name="crossJoin"/> and to a healthy target
    /// linked next to it, and returns the completion of that target.
    /// </summary>
    private static Task RunNextToPassingInputOf(CrossJoin<Row, Row, Row> crossJoin)
    {
        var healthy = new MemoryDestination<Row>();
        var inMemorySource = new MemorySource<Row>([new Row()]);
        var passingSource = new MemorySource<Row>(RowsUntil(healthy.Completion));
        inMemorySource.LinkTo(crossJoin.InMemoryTarget);
        passingSource.LinkTo(crossJoin.PassingTarget, row => row.Id % 2 == 0);
        passingSource.LinkTo(healthy, row => row.Id % 2 != 0);

        inMemorySource.Execute();
        passingSource.Execute();
        return healthy.Completion;
    }

    private static IEnumerable<Row> RowsUntil(Task completion)
    {
        var deadline = DateTime.UtcNow + Timeout;
        for (var id = 0; !completion.IsCompleted && DateTime.UtcNow < deadline; id++)
        {
            yield return new Row { Id = id };
            Thread.Sleep(1);
        }
    }

    public class Row
    {
        public int Id { get; set; }
    }

    /// <summary>
    /// Lets the rows flow for a while before <c>LinkTo</c> returns.
    /// </summary>
    private sealed class SlowLinkDestination : MemoryDestination<int>, IDataFlowLinkTarget<int>
    {
        void IDataFlowLinkTarget<int>.AddPredecessorCompletion(Task completion)
        {
            Thread.Sleep(200);
            AddPredecessorCompletion(completion);
        }
    }

    private sealed class CleanUpTransformation : RowTransformation<int>
    {
        private readonly Action _cleanUp;

        public CleanUpTransformation(Action cleanUp)
            : base(row => row) => _cleanUp = cleanUp;

        protected override void CleanUp(Task transformTask) => _cleanUp();
    }

    private sealed class SlowBatchTransformation : RowBatchTransformation<int, int>
    {
        public SlowBatchTransformation()
        {
            BatchTransform = batch =>
            {
                Thread.Sleep(1);
                return batch;
            };
        }
    }

    private class FailingBatchDestination<T> : DataFlowBatchDestination<T>
    {
        protected override void PrepareWrite() { }

        protected override void TryBulkInsertData(T[] data) =>
            throw new InvalidOperationException(FailingBatchDestination.ErrorMessage);

        protected override void FinishWrite() { }
    }

    private sealed class FailingBatchDestination : FailingBatchDestination<int>
    {
        public const string ErrorMessage = "Write failed.";
    }
}
