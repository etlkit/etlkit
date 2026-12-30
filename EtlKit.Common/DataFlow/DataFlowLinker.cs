using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Dataflow;
using EtlKit.Common.ControlFlow;
using EtlKit.Primitives;
using JetBrains.Annotations;

namespace EtlKit.Common.DataFlow
{
    /// <summary>
    /// Implements the actual TPL Dataflow linking logic behind every <c>LinkTo</c> overload on <see
    /// cref="DataFlowSource{TOutput}"/> and <see cref="DataFlowTransformation{TInput,TOutput}"/>: those
    /// classes construct a <see cref="DataFlowLinker{TOutput}"/> and delegate to it rather than
    /// duplicating the linking code.
    /// </summary>
    /// <typeparam name="TOutput">Type of the rows produced by the linking source.</typeparam>
    [SuppressMessage("ReSharper", "TemplateIsNotCompileTimeConstantProblem")]
    [PublicAPI]
    public class DataFlowLinker<TOutput>
    {
        /// <summary>
        /// The block that produces rows to be linked to a target.
        /// </summary>
        public ISourceBlock<TOutput> SourceBlock { get; set; }

        /// <inheritdoc cref="EtlKit.Primitives.ITask.DisableLogging" />
        public bool DisableLogging => CallingTask.DisableLogging;
        public DataFlowTask CallingTask { get; set; }

        /// <summary>
        /// Creates a linker for <paramref name="sourceBlock"/> on behalf of <paramref name="callingTask"/>.
        /// </summary>
        /// <param name="callingTask">The component performing the link, used for logging context.</param>
        /// <param name="sourceBlock">The block that produces rows to be linked.</param>
        public DataFlowLinker(DataFlowTask callingTask, ISourceBlock<TOutput> sourceBlock)
        {
            CallingTask = callingTask;
            SourceBlock = sourceBlock;
        }

        /// <inheritdoc cref="IDataFlowLinkSource{TOutput}.LinkTo(IDataFlowLinkTarget{TOutput})" />
        public IDataFlowLinkSource<TOutput> LinkTo(IDataFlowLinkTarget<TOutput> target) =>
            LinkTo<TOutput>(target);

        /// <inheritdoc cref="IDataFlowLinkSource{TOutput}.LinkTo{TConvert}(IDataFlowLinkTarget{TOutput})" />
        public IDataFlowLinkSource<TConvert> LinkTo<TConvert>(IDataFlowLinkTarget<TOutput> target)
        {
            AddLink(target, null);
            if (!DisableLogging)
                CallingTask.Logger.Debug(
                    CallingTask.TaskName + $" was linked to: {target.TaskName}",
                    CallingTask.TaskType,
                    "LOG",
                    CallingTask.TaskHash,
                    ControlFlow.ControlFlow.Stage,
                    ControlFlow.ControlFlow.CurrentLoadProcess?.Id
                );
            return target as IDataFlowLinkSource<TConvert>;
        }

        /// <inheritdoc cref="IDataFlowLinkSource{TOutput}.LinkTo(IDataFlowLinkTarget{TOutput}, Predicate{TOutput})" />
        public IDataFlowLinkSource<TOutput> LinkTo(
            IDataFlowLinkTarget<TOutput> target,
            Predicate<TOutput> predicate
        ) => LinkTo<TOutput>(target, predicate);

        /// <inheritdoc cref="IDataFlowLinkSource{TOutput}.LinkTo{TConvert}(IDataFlowLinkTarget{TOutput}, Predicate{TOutput})" />
        public IDataFlowLinkSource<TConvert> LinkTo<TConvert>(
            IDataFlowLinkTarget<TOutput> target,
            Predicate<TOutput> predicate
        )
        {
            if (predicate is null)
                throw new ArgumentNullException(nameof(predicate));

            AddLink(target, predicate);
            if (!DisableLogging)
                CallingTask.Logger.Debug(
                    CallingTask.TaskName + $" was linked to (with predicate): {target.TaskName}!",
                    CallingTask.TaskType,
                    "LOG",
                    CallingTask.TaskHash,
                    ControlFlow.ControlFlow.Stage,
                    ControlFlow.ControlFlow.CurrentLoadProcess?.Id
                );
            return target as IDataFlowLinkSource<TConvert>;
        }

        /// <inheritdoc cref="IDataFlowLinkSource{TOutput}.LinkTo(IDataFlowLinkTarget{TOutput}, Predicate{TOutput}, Predicate{TOutput})" />
        public IDataFlowLinkSource<TOutput> LinkTo(
            IDataFlowLinkTarget<TOutput> target,
            Predicate<TOutput> rowsToKeep,
            Predicate<TOutput> rowsIntoVoid
        ) => LinkTo<TOutput>(target, rowsToKeep, rowsIntoVoid);

        /// <inheritdoc cref="IDataFlowLinkSource{TOutput}.LinkTo{TConvert}(IDataFlowLinkTarget{TOutput}, Predicate{TOutput}, Predicate{TOutput})" />
        public IDataFlowLinkSource<TConvert> LinkTo<TConvert>(
            IDataFlowLinkTarget<TOutput> target,
            Predicate<TOutput> rowsToKeep,
            Predicate<TOutput> rowsIntoVoid
        )
        {
            if (rowsToKeep is null)
                throw new ArgumentNullException(nameof(rowsToKeep));
            if (rowsIntoVoid is null)
                throw new ArgumentNullException(nameof(rowsIntoVoid));

            AddLink(target, rowsToKeep, rowsIntoVoid);
            if (!DisableLogging)
                CallingTask.Logger.Debug(
                    CallingTask.TaskName + $" was linked to (with predicate): {target.TaskName}!",
                    CallingTask.TaskType,
                    "LOG",
                    CallingTask.TaskHash,
                    ControlFlow.ControlFlow.Stage,
                    ControlFlow.ControlFlow.CurrentLoadProcess?.Id
                );

            if (!DisableLogging)
                CallingTask.Logger.Debug(
                    CallingTask.TaskName + " discards the rows that match rowsIntoVoid!",
                    CallingTask.TaskType,
                    "LOG",
                    CallingTask.TaskHash,
                    ControlFlow.ControlFlow.Stage,
                    ControlFlow.ControlFlow.CurrentLoadProcess?.Id
                );

            return target as IDataFlowLinkSource<TConvert>;
        }

        /// <summary>
        /// Adds <paramref name="target"/> as the next link of <see cref="SourceBlock"/>: a row that
        /// matches <paramref name="predicate"/> (any row if it is <c>null</c>) and no earlier link goes
        /// to it, see <see cref="LinkRouter{T}"/>. The remaining rows that match
        /// <paramref name="rowsToDiscard"/> are discarded. The target completes once every row has
        /// been delivered.
        /// </summary>
        private void AddLink(
            IDataFlowLinkTarget<TOutput> target,
            Predicate<TOutput> predicate,
            Predicate<TOutput> rowsToDiscard = null
        )
        {
            var router = LinkRouter<TOutput>.For(SourceBlock, CallingTask.TaskName);
            if (TryGetCompletion(() => target.TargetBlock.Completion, out var targetCompletion))
            {
                router.AddRoute(target.TargetBlock, predicate, rowsToDiscard);
            }
            else
            {
                TryGetCompletion(
                    () => (target as IDataFlowDestination<TOutput>)?.Completion,
                    out targetCompletion
                );
                router.AddJoinRoute(target.TargetBlock, predicate, targetCompletion, rowsToDiscard);
            }

            if (targetCompletion is not null)
                FaultSourceWhenFaulted(SourceBlock, targetCompletion);
            target.AddPredecessorCompletion(router.Completion);
        }

        /// <summary>
        /// Reads the completion of a target. The input of a join block throws
        /// <see cref="NotSupportedException"/> instead of returning one.
        /// </summary>
        private static bool TryGetCompletion(Func<Task> getCompletion, out Task completion)
        {
            try
            {
                completion = getCompletion();
                return true;
            }
            catch (NotSupportedException)
            {
                completion = null;
                return false;
            }
        }

        /// <summary>
        /// Applies the rule every link follows when its target fails: the source is faulted with
        /// the target's error. A faulted target declines every further row, and <paramref name="source"/>
        /// would otherwise never complete. The fault reaches every other target linked to
        /// <paramref name="source"/>, which then fails instead of waiting forever.
        /// </summary>
        /// <param name="source">The block the rows come from.</param>
        /// <param name="target">The block the rows go to. The inputs of a join block have no
        /// completion of their own; for them nothing is done.</param>
        public static void FaultSourceWhenTargetFaults(
            ISourceBlock<TOutput> source,
            ITargetBlock<TOutput> target
        )
        {
            if (TryGetCompletion(() => target.Completion, out var targetCompletion))
                FaultSourceWhenFaulted(source, targetCompletion);
        }

        private static void FaultSourceWhenFaulted(
            ISourceBlock<TOutput> source,
            Task targetCompletion
        ) =>
            targetCompletion.ContinueWith(
                t => source.Fault(t.Exception!.InnerException!),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default
            );
    }
}
