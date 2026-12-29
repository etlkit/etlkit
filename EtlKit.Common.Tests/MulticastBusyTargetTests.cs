using EtlKit.Common.DataFlow;
using EtlKit.DataFlow;
using Xunit;

namespace EtlKit.Common.Tests;

/// <summary>
/// <see cref="Multicast{TInput}"/> copies every row into every output it matches, also while the
/// component behind an output is busy and postpones the rows offered to it.
/// </summary>
public class MulticastBusyTargetTests
{
    private const int RowCount = 20_000;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    // RSSL-12685: a row batch transformation holds a bounded number of rows while it processes a
    // batch and postpones the rest.
    [Fact]
    public async Task OneTargetIsBusy_EveryTargetReceivesEveryRow()
    {
        using var gate = new ManualResetEventSlim(false);
        var source = NewSource();
        var multicast = new Multicast<Row>();
        var busy = new GatedBatchTransformation(gate) { BatchSize = 100 };
        var behindBusy = new MemoryDestination<Row>();
        var free = new MemoryDestination<Row>();
        source.LinkTo(multicast);
        multicast.LinkTo(busy);
        multicast.LinkTo(free);
        busy.LinkTo(behindBusy);

        source.Execute();
        await free.Completion.WaitAsync(Timeout);
        gate.Set();
        await behindBusy.Completion.WaitAsync(Timeout);

        Assert.Equal(Enumerable.Range(0, RowCount), free.Data.Select(row => row.Id));
        Assert.Equal(Enumerable.Range(0, RowCount), behindBusy.Data.Select(row => row.Id));
    }

    // Unlike a plain link, a multicast copies a row into every output whose predicate it matches.
    [Fact]
    public async Task PredicatesOverlap_RowIsCopiedIntoEveryMatchingTarget()
    {
        var source = NewSource();
        var multicast = new Multicast<Row>();
        var byTwo = new MemoryDestination<Row>();
        var byThree = new MemoryDestination<Row>();
        source.LinkTo(multicast);
        multicast.LinkTo(byTwo, row => row.Id % 2 == 0);
        multicast.LinkTo(byThree, row => row.Id % 3 == 0);

        source.Execute();
        await byTwo.Completion.WaitAsync(Timeout);
        await byThree.Completion.WaitAsync(Timeout);

        var all = Enumerable.Range(0, RowCount).ToList();
        Assert.Equal(all.Where(id => id % 2 == 0), byTwo.Data.Select(row => row.Id));
        Assert.Equal(all.Where(id => id % 3 == 0), byThree.Data.Select(row => row.Id));
    }

    private static MemorySource<Row> NewSource() =>
        new(Enumerable.Range(0, RowCount).Select(id => new Row { Id = id }));

    public class Row
    {
        public int Id { get; set; }
    }

    private sealed class GatedBatchTransformation : RowBatchTransformation<Row, Row>
    {
        public GatedBatchTransformation(ManualResetEventSlim gate)
        {
            BatchTransform = batch =>
            {
                gate.Wait();
                return batch;
            };
        }
    }
}
