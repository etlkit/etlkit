using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Dataflow;

namespace EtlKit.Common.DataFlow
{
    /// <summary>
    /// The only link of a source block; delivers its rows to the targets linked to it with
    /// <see cref="DataFlowLinker{TOutput}"/>. Each row is offered to the first link whose predicate
    /// it matches and to no other: a target that postpones the row takes it from the source later,
    /// and until then the source holds it. TPL Dataflow would instead offer a postponed row to the
    /// next link, so a busy target would lose rows to a later link.
    /// </summary>
    /// <remarks>
    /// The router passes itself to the targets as the row's source and forwards their reserve and
    /// consume calls to the real source, the way TPL Dataflow's own filtered links do. It holds no
    /// rows of its own.
    /// </remarks>
    /// <typeparam name="T">Type of the rows.</typeparam>
    internal sealed class LinkRouter<T> : ITargetBlock<T>, ISourceBlock<T>
    {
        private static readonly ConditionalWeakTable<ISourceBlock<T>, LinkRouter<T>> Routers =
            new();

        private readonly ISourceBlock<T> _source;
        private readonly string _sourceName;
        private readonly TaskCompletionSource<bool> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _routesLock = new();
        private Route[] _routes = [];
        private bool _linked;
        private volatile bool _routingStarted;
        private volatile bool _discardsUnmatched;

        private LinkRouter(ISourceBlock<T> source, string sourceName)
        {
            _source = source;
            _sourceName = sourceName;
        }

        /// <summary>
        /// Completes when the source has completed, that is when every row has been taken by a
        /// target; faults when the source fails or a row cannot be delivered.
        /// </summary>
        public Task Completion => _completion.Task;

        /// <summary>
        /// Returns the router of <paramref name="source"/>, creating it on the first call.
        /// </summary>
        public static LinkRouter<T> For(ISourceBlock<T> source, string sourceName) =>
            Routers.GetValue(source, s => new LinkRouter<T>(s, sourceName));

        /// <summary>
        /// Adds a link after the existing ones. A row that matches <paramref name="predicate"/>
        /// (any row if it is <c>null</c>) and no earlier link goes to <paramref name="target"/>.
        /// </summary>
        /// <param name="target">The block the rows go to.</param>
        /// <param name="predicate">The rows for this link; any row if it is <c>null</c>.</param>
        /// <param name="rowsToDiscard">The rows to discard if this link does not take them, added
        /// together with it so that no row is routed in between; <c>null</c> for none.</param>
        /// <exception cref="InvalidOperationException">The source has already started to send
        /// rows.</exception>
        public void AddRoute(
            ITargetBlock<T> target,
            Predicate<T> predicate,
            Predicate<T> rowsToDiscard = null
        ) => AddRoute(new Route(target, predicate), rowsToDiscard);

        /// <summary>
        /// Adds a link to one input of a join. The join takes no more rows of this input once its
        /// other input has ended; the rows it declines are discarded, and the other links still get
        /// theirs.
        /// </summary>
        /// <param name="target">The input of the join.</param>
        /// <param name="predicate">The rows for this link; any row if it is <c>null</c>.</param>
        /// <param name="joinCompletion">Completion of the whole join, which tells whether it
        /// declined the rows because it failed; <c>null</c> if it is not known.</param>
        /// <param name="rowsToDiscard">The rows to discard if this link does not take them, added
        /// together with it so that no row is routed in between; <c>null</c> for none.</param>
        /// <exception cref="InvalidOperationException">The source has already started to send
        /// rows.</exception>
        public void AddJoinRoute(
            ITargetBlock<T> target,
            Predicate<T> predicate,
            Task joinCompletion,
            Predicate<T> rowsToDiscard = null
        ) =>
            AddRoute(
                new Route(target, predicate, joinCompletion ?? Task.CompletedTask),
                rowsToDiscard
            );

        /// <summary>
        /// Makes the router discard a row that matches none of the links, including the links added
        /// later, instead of failing.
        /// </summary>
        public void DiscardUnmatchedRows() => _discardsUnmatched = true;

        private void AddRoute(Route route, Predicate<T> rowsToDiscard)
        {
            lock (_routesLock)
            {
                // A row that matches none of the links fails the flow, so a link added while the
                // rows flow would work or not depending on timing.
                if (_routingStarted)
                    throw new InvalidOperationException(
                        $"{_sourceName} has already started to send rows. Add all its links before "
                            + "the source is executed."
                    );

                Route[] routes = [.. _routes, route];
                if (rowsToDiscard is not null)
                    routes = [.. routes, new Route(null, rowsToDiscard)];
                Volatile.Write(ref _routes, routes);

                if (_linked)
                    return;
                _linked = true;
            }

            _source.LinkTo(this, new DataflowLinkOptions());
            // The completion of the source can come later than the last row and carry an error of
            // its own, as in a transformation that cleans up after its rows. A link that propagates
            // completion would report the end of the rows instead.
            _source.Completion.ContinueWith(
                t =>
                {
                    if (t.IsFaulted)
                        Fail(ErrorOf(t));
                    else
                        Complete();
                },
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default
            );
            DataFlowLinker<T>.FaultSourceWhenTargetFaults(_source, this);
        }

        /// <inheritdoc />
        public DataflowMessageStatus OfferMessage(
            DataflowMessageHeader messageHeader,
            T messageValue,
            ISourceBlock<T> source,
            bool consumeToAccept
        )
        {
            if (_completion.Task.IsCompleted)
                return DataflowMessageStatus.DecliningPermanently;

            if (!_routingStarted)
            {
                lock (_routesLock)
                    _routingStarted = true;
            }

            foreach (var route in Volatile.Read(ref _routes))
            {
                if (route.Predicate is not null && !route.Predicate(messageValue))
                    continue;
                if (route.Target is null)
                    return Discard(messageHeader, consumeToAccept);

                var status = route.Target.OfferMessage(
                    messageHeader,
                    messageValue,
                    this,
                    consumeToAccept
                );
                if (status != DataflowMessageStatus.DecliningPermanently)
                    return status;

                if (route.JoinCompletion is not null)
                {
                    route.HasDeclined = true;
                    return Discard(messageHeader, consumeToAccept);
                }

                FailDeclined(route.Target);
                return status;
            }

            if (_discardsUnmatched)
                return Discard(messageHeader, consumeToAccept);

            Fail(
                new InvalidOperationException(
                    $"A row of {_sourceName} matched no link. Add a link without a predicate, or a "
                        + "VoidDestination, for the rows that are not processed."
                )
            );
            return DataflowMessageStatus.DecliningPermanently;
        }

        private DataflowMessageStatus Discard(
            DataflowMessageHeader messageHeader,
            bool consumeToAccept
        )
        {
            if (!consumeToAccept)
                return DataflowMessageStatus.Accepted;
            _source.ConsumeMessage(messageHeader, this, out var consumed);
            return consumed ? DataflowMessageStatus.Accepted : DataflowMessageStatus.NotAvailable;
        }

        /// <summary>
        /// A target declines rows for good once it has failed or completed. Its own error is
        /// passed on, so the source and the other targets fail with it. A target that completed
        /// before the source would lose the row, so that is an error too.
        /// </summary>
        private void FailDeclined(ITargetBlock<T> target) =>
            // A failed block declines rows as soon as it is faulted, a moment before its
            // completion reports the error, so the error is taken once the completion has it.
            target.Completion.ContinueWith(
                t =>
                    Fail(
                        t.IsFaulted
                            ? ErrorOf(t)
                            : new InvalidOperationException(
                                $"A target linked to {_sourceName} declined a row: it completed before the source."
                            )
                    ),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            );

        /// <summary>
        /// Returns the error a task failed with, without the <see cref="AggregateException"/>
        /// wrappers added by the tasks it was passed through.
        /// </summary>
        private static Exception ErrorOf(Task failed) =>
            failed.Exception!.Flatten().InnerException!;

        private void Fail(Exception exception) => _completion.TrySetException(exception);

        /// <summary>
        /// Completes the router. A join that has declined rows is waited for first: only its
        /// completion tells whether it had enough rows or failed.
        /// </summary>
        public void Complete() =>
            Task.WhenAll(
                    Volatile
                        .Read(ref _routes)
                        .Where(route => route.HasDeclined)
                        .Select(route => route.JoinCompletion)
                )
                .ContinueWith(
                    joins =>
                    {
                        if (joins.IsFaulted)
                            Fail(ErrorOf(joins));
                        else
                            _completion.TrySetResult(true);
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default
                );

        /// <inheritdoc />
        void IDataflowBlock.Fault(Exception exception) => Fail(exception);

        /// <inheritdoc />
        public T ConsumeMessage(
            DataflowMessageHeader messageHeader,
            ITargetBlock<T> target,
            out bool messageConsumed
        ) => _source.ConsumeMessage(messageHeader, this, out messageConsumed);

        /// <inheritdoc />
        public bool ReserveMessage(DataflowMessageHeader messageHeader, ITargetBlock<T> target) =>
            _source.ReserveMessage(messageHeader, this);

        /// <inheritdoc />
        public void ReleaseReservation(
            DataflowMessageHeader messageHeader,
            ITargetBlock<T> target
        ) => _source.ReleaseReservation(messageHeader, this);

        /// <inheritdoc />
        public IDisposable LinkTo(ITargetBlock<T> target, DataflowLinkOptions linkOptions) =>
            throw new NotSupportedException(
                "Link the targets with DataFlowLinker; the router only forwards their rows."
            );

        private sealed class Route
        {
            private volatile bool _hasDeclined;

            public Route(ITargetBlock<T> target, Predicate<T> predicate, Task joinCompletion = null)
            {
                Target = target;
                Predicate = predicate;
                JoinCompletion = joinCompletion;
            }

            public ITargetBlock<T> Target { get; }

            public Predicate<T> Predicate { get; }

            /// <summary>
            /// Completion of the join the target is an input of; <c>null</c> for other targets.
            /// </summary>
            public Task JoinCompletion { get; }

            /// <summary>
            /// Whether the join has declined a row of this link.
            /// </summary>
            public bool HasDeclined
            {
                get => _hasDeclined;
                set => _hasDeclined = value;
            }
        }
    }
}
