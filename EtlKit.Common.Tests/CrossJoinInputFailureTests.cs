using EtlKit.Common.DataFlow;
using EtlKit.DataFlow;
using Xunit;

namespace EtlKit.Common.Tests;

/// <summary>
/// A destination behind a <see cref="CrossJoin{TInput1, TInput2, TOutput}"/> must not complete
/// successfully with part of the rows.
/// </summary>
public class CrossJoinInputFailureTests
{
    private const string ErrorMessage = "Row failed.";
    private const int FailingRow = 50;

    // RSSL-12688
    [Fact]
    public Task ComponentBeforePassingInputFails_DestinationFailsWithItsError() =>
        AssertDestinationFails(ThrowOnFailingRow, (inMemory, passing) => inMemory * passing);

    // RSSL-12688
    [Fact]
    public Task CrossJoinFuncFails_DestinationFailsWithItsError() =>
        AssertDestinationFails(
            row => row,
            (inMemory, passing) => inMemory * ThrowOnFailingRow(passing)
        );

    private static int ThrowOnFailingRow(int row) =>
        row == FailingRow ? throw new InvalidOperationException(ErrorMessage) : row;

    private static async Task AssertDestinationFails(
        Func<int, int> beforePassingInput,
        Func<int, int, int> crossJoinFunc
    )
    {
        var inMemorySource = new MemorySource<int>([1, 2]);
        var passingSource = new MemorySource<int>(Enumerable.Range(0, 2 * FailingRow));
        var transformation = new RowTransformation<int>(beforePassingInput);
        var crossJoin = new CrossJoin<int, int, int>(crossJoinFunc);
        var destination = new MemoryDestination<int>();
        inMemorySource.LinkTo(crossJoin.InMemoryTarget);
        passingSource.LinkTo(transformation);
        transformation.LinkTo(crossJoin.PassingTarget);
        crossJoin.LinkTo(destination);

        inMemorySource.Execute();
        passingSource.Execute();

        var error = await Assert.ThrowsAnyAsync<Exception>(
            () => destination.Completion.WaitAsync(TimeSpan.FromSeconds(30))
        );
        Assert.Equal(ErrorMessage, error.GetBaseException().Message);
    }
}
