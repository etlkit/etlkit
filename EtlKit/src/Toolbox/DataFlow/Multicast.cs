using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Dataflow;
using EtlKit.Common.DataFlow;
using EtlKit.Primitives;
using Microsoft.Extensions.Logging;
using DataFlow_TypeInfo = EtlKit.Common.DataFlow.TypeInfo;
using TypeInfo = EtlKit.Common.DataFlow.TypeInfo;

namespace EtlKit.DataFlow
{
    /// <summary>
    /// A multicast duplicates data from the input into two outputs.
    /// </summary>
    /// <typeparam name="TInput">Type of input data.</typeparam>
    /// <example>
    /// <code>
    /// Multicast&lt;MyDataRow&gt; multicast = new Multicast&lt;MyDataRow&gt;();
    /// multicast.LinkTo(dest1);
    /// multicast.LinkTo(dest2);
    /// </code>
    /// </example>
    [PublicAPI]
    public class Multicast<TInput> : DataFlowTransformation<TInput, TInput>
    {
        /* ITask Interface */
        public sealed override string TaskName { get; set; } = "Multicast - duplicate data";

        /* Public Properties */
        /// <inheritdoc />
        public override ITargetBlock<TInput> TargetBlock => _input;

        /// <summary>
        /// An output of its own, created on first access, for linking with TPL Dataflow directly.
        /// <c>LinkTo</c> does not use it.
        /// </summary>
        public override ISourceBlock<TInput> SourceBlock => _sourceBlock ??= AddOutput();

        /* Private stuff */
        private readonly ActionBlock<TInput> _input;
        private readonly List<Output> _outputs = new();
        private BufferBlock<TInput> _sourceBlock;
        private DataFlow_TypeInfo TypeInfo { get; set; }
        private ObjectCopy<TInput> ObjectCopy { get; set; }

        public Multicast()
            : this(logger: null) { }

        /// <summary>
        /// Creates a new instance with an injected logger.
        /// </summary>
        public Multicast([CanBeNull] ILogger<Multicast<TInput>> logger)
            : base(logger)
        {
            TypeInfo = new DataFlow_TypeInfo(typeof(TInput)).GatherTypeInfo();
            ObjectCopy = new ObjectCopy<TInput>(TypeInfo);
            _input = new ActionBlock<TInput>(SendToOutputs);
            _input.Completion.ContinueWith(
                CompleteOutputs,
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default
            );
        }

        public Multicast(string name)
            : this()
        {
            TaskName = name;
        }

        /// <inheritdoc />
        public override IDataFlowLinkSource<TInput> LinkTo(IDataFlowLinkTarget<TInput> target) =>
            new DataFlowLinker<TInput>(this, AddOutput()).LinkTo(target);

        /// <inheritdoc />
        public override IDataFlowLinkSource<TInput> LinkTo(
            IDataFlowLinkTarget<TInput> target,
            Predicate<TInput> predicate
        )
        {
            if (predicate is null)
                throw new ArgumentNullException(nameof(predicate));

            return new DataFlowLinker<TInput>(this, AddOutput(predicate)).LinkTo(target);
        }

        /// <inheritdoc />
        public override IDataFlowLinkSource<TInput> LinkTo(
            IDataFlowLinkTarget<TInput> target,
            Predicate<TInput> rowsToKeep,
            Predicate<TInput> rowsIntoVoid
        )
        {
            if (rowsToKeep is null)
                throw new ArgumentNullException(nameof(rowsToKeep));
            if (rowsIntoVoid is null)
                throw new ArgumentNullException(nameof(rowsIntoVoid));

            return new DataFlowLinker<TInput>(this, AddOutput(rowsToKeep)).LinkTo(target);
        }

        /// <inheritdoc />
        public override IDataFlowLinkSource<TConvert> LinkTo<TConvert>(
            IDataFlowLinkTarget<TInput> target
        ) => new DataFlowLinker<TInput>(this, AddOutput()).LinkTo<TConvert>(target);

        /// <inheritdoc />
        public override IDataFlowLinkSource<TConvert> LinkTo<TConvert>(
            IDataFlowLinkTarget<TInput> target,
            Predicate<TInput> predicate
        )
        {
            if (predicate is null)
                throw new ArgumentNullException(nameof(predicate));

            return new DataFlowLinker<TInput>(this, AddOutput(predicate)).LinkTo<TConvert>(target);
        }

        /// <inheritdoc />
        public override IDataFlowLinkSource<TConvert> LinkTo<TConvert>(
            IDataFlowLinkTarget<TInput> target,
            Predicate<TInput> rowsToKeep,
            Predicate<TInput> rowsIntoVoid
        )
        {
            if (rowsToKeep is null)
                throw new ArgumentNullException(nameof(rowsToKeep));
            if (rowsIntoVoid is null)
                throw new ArgumentNullException(nameof(rowsIntoVoid));

            return new DataFlowLinker<TInput>(this, AddOutput(rowsToKeep)).LinkTo<TConvert>(target);
        }

        /// <inheritdoc />
        public override void LinkErrorTo(IDataFlowLinkTarget<EtlKitError> target) =>
            ErrorHandler.LinkErrorTo(target, _input.Completion);

        private BufferBlock<TInput> AddOutput(Predicate<TInput> filter = null)
        {
            var output = new Output(new BufferBlock<TInput>(), filter);
            lock (_outputs)
                _outputs.Add(output);
            if (_input.Completion.IsCompleted)
                CompleteOutputs(_input.Completion);
            return output.Buffer;
        }

        private Output[] SnapshotOutputs()
        {
            lock (_outputs)
                return _outputs.ToArray();
        }

        private void SendToOutputs(TInput row)
        {
            var matching = SnapshotOutputs()
                .Where(output => output.Filter is null || output.Filter(row))
                .Select(output => output.Buffer);
            foreach (var buffer in matching)
            {
                // An output declines rows only after it was faulted, which happens when its target
                // fails. Faulting the input then passes the failure to the multicast's source.
                if (!buffer.Post(Clone(row)) && buffer.Completion.IsFaulted)
                    ExceptionDispatchInfo
                        .Capture(buffer.Completion.Exception!.InnerException!)
                        .Throw();
            }
        }

        private void CompleteOutputs(Task inputCompletion)
        {
            foreach (IDataflowBlock buffer in SnapshotOutputs().Select(output => output.Buffer))
                if (inputCompletion.IsFaulted)
                    buffer.Fault(inputCompletion.Exception!.InnerException!);
                else
                    buffer.Complete();
        }

        /// <summary>
        /// One linked output. A row that fails <see cref="Filter"/> is never put into
        /// <see cref="Buffer"/>: a buffered row that its target declines would block the output.
        /// </summary>
        private sealed class Output
        {
            public Output(BufferBlock<TInput> buffer, Predicate<TInput> filter)
            {
                Buffer = buffer;
                Filter = filter;
            }

            public BufferBlock<TInput> Buffer { get; }

            public Predicate<TInput> Filter { get; }
        }

        private TInput Clone(TInput row)
        {
            TInput clone = ObjectCopy.Clone(row);
            LogProgress();
            return clone;
        }
    }

    /// <summary>
    /// A multicast duplicates data from the input into two outputs. The non generic version or the multicast
    /// excepct a dynamic object as input and has two output with the copies of the input.
    /// </summary>
    /// <see cref="Multicast{TInput}"></see>
    /// <example>
    /// <code>
    /// //Non generic Multicast works with dynamic object as input and output
    /// Multicast multicast = new Multicast();
    /// multicast.LinkTo(dest1);
    /// multicast.LinkTo(dest2);
    /// </code>
    /// </example>
    [PublicAPI]
    public class Multicast : Multicast<ExpandoObject>
    {
        public Multicast() { }

        /// <summary>
        /// Creates a new instance with an injected logger.
        /// </summary>
        public Multicast(ILogger<Multicast> logger)
            : base(logger) { }

        public Multicast(string name)
            : base(name) { }
    }
}
