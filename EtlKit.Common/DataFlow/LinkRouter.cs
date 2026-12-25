using System;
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
        /// (any row if it is <c>null</c>) and no earlier link goes to <paramref name="target"/>,
        /// or is discarded if <paramref name="target"/> is <c>null</c>.
        /// </summary>
        public void AddRoute(ITargetBlock<T> target, Predicate<T> predicate)
        {
            lock (_routesLock)
            {
                var routes = new Route[_routes.Length + 1];
                _routes.CopyTo(routes, 0);
                routes[routes.Length - 1] = new Route(target, predicate);
                Volatile.Write(ref _routes, routes);

                if (_linked)
                    return;
                _linked = true;
            }

            _source.LinkTo(this, new DataflowLinkOptions { PropagateCompletion = true });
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
                if (status == DataflowMessageStatus.DecliningPermanently)
                    FailDeclined(route.Target);
                return status;
            }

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
        /// passed on, so the source and the other targets fail with it.
        /// </summary>
        private void FailDeclined(ITargetBlock<T> target)
        {
            Task completion = null;
            try
            {
                completion = target.Completion;
            }
            catch (NotSupportedException)
            {
                // The inputs of a join block have no completion of their own.
            }

            var completedEarly = new InvalidOperationException(
                $"A target linked to {_sourceName} declined a row: it completed before the source."
            );
            if (completion is null)
            {
                Fail(completedEarly);
                return;
            }

            // A failed block declines rows as soon as it is faulted, a moment before its
            // completion reports the error, so the error is taken once the completion has it.
            completion.ContinueWith(
                t => Fail(t.IsFaulted ? t.Exception!.InnerException! : completedEarly),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            );
        }

        private void Fail(Exception exception) => _completion.TrySetException(exception);

        /// <inheritdoc />
        public void Complete() => _completion.TrySetResult(true);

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
            public Route(ITargetBlock<T> target, Predicate<T> predicate)
            {
                Target = target;
                Predicate = predicate;
            }

            public ITargetBlock<T> Target { get; }

            public Predicate<T> Predicate { get; }
        }
    }
}
