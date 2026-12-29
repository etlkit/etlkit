using EtlKit.Common.DataFlow;
using EtlKit.DataFlow;
using Xunit;

namespace EtlKit.Common.Tests;

/// <summary>
/// A join needs no more rows of one input once the other input has ended. The rows it does not take
/// are not an error for the component they come from, but a failure of the join is.
/// </summary>
public class MergeJoinRoutingTests
{
    private const int ShortInput = 5;
    private const int LongInput = 60;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly MergeJoin<Row> _join;
    private readonly MemoryDestination<Row> _joined = new();
    private readonly MemoryDestination<Row> _other = new();

    private Func<Row, Row> _joinFunction = first => first;

    public MergeJoinRoutingTests()
    {
        _join = new MergeJoin<Row>((first, _) => _joinFunction(first));
        _join.LinkTo(_joined);
    }

    // RSSL-12686
    [Fact]
    public async Task OtherInputEnds_OtherTargetBehindMulticastGetsEveryRow()
    {
        var multicast = new Multicast<Row>();
        var longSource = new MemorySource<Row>(RowsAfterJoinEnds());
        var shortSource = new MemorySource<Row>(Rows(1, ShortInput));
        shortSource.LinkTo(_join.Target1);
        longSource.LinkTo(multicast);
        multicast.LinkTo(_join.Target2);
        multicast.LinkTo(_other);

        shortSource.Execute();
        longSource.Execute();
        await _other.Completion.WaitAsync(Timeout);

        Assert.Equal(Enumerable.Range(1, LongInput), _other.Data.Select(row => row.Id));
        Assert.Equal(Enumerable.Range(1, ShortInput), _joined.Data.Select(row => row.Id));
    }

    // RSSL-12686
    [Fact]
    public async Task OtherInputEnds_OtherTargetOfTheSameSourceGetsItsRows()
    {
        var longSource = new MemorySource<Row>(RowsAfterJoinEnds());
        var shortSource = new MemorySource<Row>(Rows(1, ShortInput));
        shortSource.LinkTo(_join.Target1);
        longSource.LinkTo(_join.Target2, row => row.Id <= 50);
        longSource.LinkTo(_other);

        shortSource.Execute();
        longSource.Execute();
        await _other.Completion.WaitAsync(Timeout);

        Assert.Equal(Enumerable.Range(51, 10), _other.Data.Select(row => row.Id));
        Assert.Equal(Enumerable.Range(1, ShortInput), _joined.Data.Select(row => row.Id));
    }

    // RSSL-12686
    [Fact]
    public async Task OtherInputFails_OtherTargetFailsWithItsError()
    {
        var failing = new RowTransformation<Row>(row =>
            row.Id == 3 ? throw new InvalidOperationException("Input failed.") : row
        );
        var longSource = new MemorySource<Row>(RowsAfterJoinEnds());
        var shortSource = new MemorySource<Row>(Rows(1, ShortInput));
        shortSource.LinkTo(failing);
        failing.LinkTo(_join.Target1);
        longSource.LinkTo(_join.Target2, row => row.Id <= 50);
        longSource.LinkTo(_other);

        shortSource.Execute();
        longSource.Execute();

        await AssertOtherTargetFailsWith("Input failed.");
    }

    // RSSL-12686
    [Fact]
    public async Task JoinFunctionFails_OtherTargetFailsWithItsError()
    {
        _joinFunction = _ => throw new InvalidOperationException("Join failed.");
        var firstSource = new MemorySource<Row>(RowsUntilOtherTargetCompletes());
        var secondSource = new MemorySource<Row>(RowsUntilOtherTargetCompletes());
        firstSource.LinkTo(_join.Target1);
        secondSource.LinkTo(_join.Target2, row => row.Id % 2 == 0);
        secondSource.LinkTo(_other);

        var running = Task.WhenAll(
            Task.Run(() => firstSource.Execute()),
            Task.Run(() => secondSource.Execute())
        );

        await AssertOtherTargetFailsWith("Join failed.");
        await running;
    }

    private IEnumerable<Row> RowsAfterJoinEnds()
    {
        foreach (var row in Rows(1, ShortInput))
            yield return row;
        Task.WhenAny(_joined.Completion).Wait(Timeout);
        foreach (var row in Rows(ShortInput + 1, LongInput - ShortInput))
            yield return row;
    }

    private IEnumerable<Row> RowsUntilOtherTargetCompletes()
    {
        var deadline = DateTime.UtcNow + Timeout;
        for (var id = 1; !_other.Completion.IsCompleted && DateTime.UtcNow < deadline; id++)
        {
            yield return new Row { Id = id };
            Thread.Sleep(1);
        }
    }

    private static IEnumerable<Row> Rows(int first, int count) =>
        Enumerable.Range(first, count).Select(id => new Row { Id = id });

    private async Task AssertOtherTargetFailsWith(string message)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(
            () => _other.Completion.WaitAsync(Timeout)
        );
        Assert.Equal(message, error.GetBaseException().Message);
    }

    public class Row
    {
        public int Id { get; set; }
    }
}
