using System.Linq;
using System.Text;
using System.Threading;
using EtlKit.Common;
using EtlKit.Common.DataFlow;
using EtlKit.ControlFlow;
using EtlKit.Helper;
using EtlKit.Primitives;
using Microsoft.Extensions.Logging;

namespace EtlKit.DataFlow
{
    /// <summary>
    /// Inserts, updates and (optionally) deletes data in db target.
    /// </summary>
    /// <typeparam name="TInput">Type of input data.</typeparam>
    /// <example>
    /// <code>
    /// </code>
    /// </example>
    [PublicAPI]
    public class DbMerge<TInput>
        : DataFlowTransformation<TInput, TInput>,
            IDataFlowBatchDestination<TInput>
    {
        /* ITask Interface */
        public override string TaskName { get; set; } = "Insert, update or delete in destination";

        public async Task ExecuteAsync() =>
            await OutputSource.ExecuteAsync(CancellationToken.None).ConfigureAwait(false);

        public void Execute() => OutputSource.Execute(CancellationToken.None);

        /* Public Properties */
        public override ISourceBlock<TInput> SourceBlock => OutputSource.SourceBlock;
        public override ITargetBlock<TInput> TargetBlock => Lookup.TargetBlock;
        public DeltaMode DeltaMode { get; set; }
        public TableDefinition DestinationTableDefinition { get; set; }
        public string TableName
        {
            get => _tableName;
            set
            {
                _tableName = value;
                DestinationTableAsSource = new DbSource<TInput>(ConnectionManager, TableName);
                DestinationTable = new DbDestination<TInput>(
                    ConnectionManager,
                    TableName,
                    BatchSize
                );
                InitInternalFlow();
                InitOutputFlow();
            }
        }

        /// <summary>
        /// Rows of the written batches and the rows deleted from the destination, each with its
        /// <see cref="ChangeAction"/>. After a failure it has no rows of the batch that was not
        /// written, so it tells which changes are already in the table.
        /// </summary>
        public List<TInput> DeltaTable { get; set; } = new();
        public bool UseTruncateMethod
        {
            get
            {
                if (IdColumnNames == null || IdColumnNames?.Count == 0)
                    return true;
                return _useTruncateMethod;
            }
            set { _useTruncateMethod = value; }
        }

        private bool _useTruncateMethod;

        private int _batchSize = DbDestination.DefaultBatchSize;

        /// <summary>
        /// Number of rows written to the destination table in one batch. Can be set before or after
        /// <see cref="TableName"/>, but not once the data flow is running.
        /// </summary>
        public int BatchSize
        {
            get => _batchSize;
            set
            {
                _batchSize = value;
                if (DestinationTable != null)
                {
                    DestinationTable.BatchSize = value;
                    LinkLookupToDestinationTable();
                    Completion = CompleteMergeAsync(DestinationTable.Completion);
                }
            }
        }

        public MergeProperties MergeProperties { get; set; } = new();

        /* Private stuff */
        private List<string> IdColumnNames =>
            MergeProperties.IdPropertyNames?.Count > 0
                ? MergeProperties.IdPropertyNames
                : TypeInfo?.IdColumnNames;

        private ObjectNameDescriptor TN => new(TableName, QB, QE);
        private LookupTransformation<TInput, TInput> Lookup { get; set; }
        private DbSource<TInput> DestinationTableAsSource { get; set; }
        private DbDestination<TInput> DestinationTable { get; set; }
        private IDisposable _destinationTableLink;
        private TInput[] _currentBatch;

        /// <summary>
        /// Rows of the written batches that the source marks as deleted, until <see cref="DeltaTable"/>
        /// gets the deleted rows.
        /// </summary>
        private readonly List<TInput> _deletedByWrittenBatches = new();
        private List<TInput> InputData => Lookup.LookupData;
        private Dictionary<string, TInput> InputDataDict { get; set; }
        private CustomSource<TInput> OutputSource { get; set; }
        private bool WasTruncationExecuted { get; set; }
        private DBMergeTypeInfo TypeInfo { get; set; }

        public DbMerge()
            : this(null, null) { }

        /// <summary>
        /// Creates a new instance with an injected logger.
        /// </summary>
        public DbMerge(ILogger<DbMerge<TInput>> logger)
            : base(logger) { }

        public DbMerge(string tableName)
            : this(null, tableName) { }

        public DbMerge(
            IConnectionManager connectionManager,
            string tableName,
            int batchSize = DbDestination.DefaultBatchSize
        )
        {
            BatchSize = batchSize;
            if (connectionManager != null)
                ConnectionManager = connectionManager;
            if (!string.IsNullOrEmpty(tableName))
                TableName = tableName;
        }

        protected sealed override void OnConnectionManagerChanged(IConnectionManager value)
        {
            if (DestinationTableAsSource is not null)
                DestinationTableAsSource.ConnectionManager = value;
            if (DestinationTable is not null)
                DestinationTable.ConnectionManager = value;
            base.OnConnectionManagerChanged(value);
        }

        public ChangeAction? GetChangeAction(TInput row)
        {
            if (TypeInfo.IsDynamic)
            {
                var r = row as IDictionary<string, object>;
                if (!r!.ContainsKey("ChangeAction"))
                    r.Add("ChangeAction", null as ChangeAction?);
                return r["ChangeAction"] as ChangeAction?;
            }

            if (TypeInfo.ChangeActionProperty != null)
            {
                return TypeInfo.ChangeActionProperty.GetValue(row) as ChangeAction?;
            }

            throw new EtlKitNotSupportedException(
                "Objects used for merge must inherit from MergeableRow or"
                    + "contain a property ChangeAction (public ChangeAction? ChangeAction {get;set;}"
            );
        }

        public void SetChangeAction(TInput row, ChangeAction? changeAction)
        {
            if (TypeInfo.IsDynamic)
            {
                dynamic r = row as ExpandoObject;
                r!.ChangeAction = changeAction;
            }
            else if (TypeInfo.ChangeActionProperty != null)
            {
                TypeInfo.ChangeActionProperty.SetValueOrThrow(row, changeAction);
            }
            else
                throw new EtlKitNotSupportedException(
                    "Objects used for merge must inherit from MergeableRow or"
                        + "contain a property ChangeAction (public ChangeAction? ChangeAction {get;set;}"
                );
        }

        public string GetUniqueId(TInput row)
        {
            StringBuilder resultBuilder = new();
            if (TypeInfo.IsDynamic && MergeProperties.IdPropertyNames.Count > 0)
            {
                var r = row as IDictionary<string, object>;
                foreach (var idColumn in MergeProperties.IdPropertyNames)
                {
                    if (!r!.ContainsKey(idColumn))
                        r.Add(idColumn, null);
                    resultBuilder.Append(r[idColumn]);
                }
                return resultBuilder.ToString();
            }

            if (TypeInfo.IdAttributeProps.Count <= 0)
            {
                throw new EtlKitNotSupportedException(
                    "Objects used for merge must at least define a id column"
                        + "to identify matching rows - please use the IdColumn attribute or add a property name in the MergeProperties.IdProperyNames list."
                );
            }

            foreach (var propInfo in TypeInfo.IdAttributeProps)
                resultBuilder.Append(propInfo?.GetValue(row));
            return resultBuilder.ToString();
        }

        public bool GetIsDeletion(TInput row)
        {
            if (TypeInfo.IsDynamic && MergeProperties.DeletionProperties.Count > 0)
            {
                return FindDeletionDynamicProperty(row as IDictionary<string, object>);
            }

            if (TypeInfo.DeleteAttributeProps.Count <= 0)
            {
                return false;
            }

            return TypeInfo.DeleteAttributeProps.TrueForAll(tuple =>
                tuple.Item1?.GetValue(row)?.Equals(tuple.Item2) ?? false
            );
        }

        private bool FindDeletionDynamicProperty(IDictionary<string, object> r)
        {
            var result = true;
            foreach (var deleteColumn in MergeProperties.DeletionProperties)
            {
                if (r!.TryGetValue(deleteColumn.Key, out var property))
                    result &= property?.Equals(deleteColumn.Value) ?? true;
                else
                    result = false;
            }

            return result;
        }

        public void SetChangeDate(TInput row, DateTime changeDate)
        {
            if (TypeInfo.IsDynamic)
            {
                dynamic r = row as ExpandoObject;
                r!.ChangeDate = changeDate;
            }
            else if (TypeInfo.ChangeDateProperty != null)
            {
                TypeInfo.ChangeDateProperty.SetValueOrThrow(row, changeDate);
            }
            else
                throw new EtlKitNotSupportedException(
                    "Objects used for merge must inherit from MergeableRow or "
                        + "contain a property ChangeDate (public DateTime ChangeDate {get;set;}"
                );
        }

        public bool AreEqual(object self, object other)
        {
            if (other == null || self == null)
                return false;
            if (TypeInfo.IsDynamic)
            {
                return CompareDynamicObjects(
                    self as IDictionary<string, object>,
                    other as IDictionary<string, object>
                );
            }

            return TypeInfo.CompareAttributeProps.Count > 0
                && TypeInfo.CompareAttributeProps.TrueForAll(propInfo =>
                    propInfo?.GetValue(self)?.Equals(propInfo.GetValue(other)) ?? false
                );
        }

        private bool CompareDynamicObjects(
            IDictionary<string, object> self,
            IDictionary<string, object> other
        ) =>
            MergeProperties.ComparePropertyNames.TrueForAll(compColumn =>
                self!.ContainsKey(compColumn)
                && other!.ContainsKey(compColumn)
                && self[compColumn]!.Equals(other[compColumn])
            );

        private void InitInternalFlow()
        {
            Lookup = new LookupTransformation<TInput, TInput>(
                DestinationTableAsSource,
                UpdateRowWithDeltaInfo
            );

            DestinationTable.BeforeBatchWrite = batch =>
            {
                _currentBatch = batch;

                if (!UseTruncateMethod)
                {
                    var replacedRows = batch
                        .Where(row =>
                            GetChangeAction(row) != ChangeAction.Insert
                            && GetChangeAction(row) != ChangeAction.Exists
                        )
                        .ToArray();
                    DestinationTable.DeleteReplacedRows =
                        replacedRows.Length > 0
                            ? connection => SqlDeleteIds(replacedRows, connection)
                            : null;
                    return batch
                        .Where(row =>
                            GetChangeAction(row) == ChangeAction.Insert
                            || GetChangeAction(row) == ChangeAction.Update
                        )
                        .ToArray();
                }

                if (DeltaMode == DeltaMode.Delta)
                    throw new EtlKitNotSupportedException(
                        "If you provide a delta load, you must define at least one compare column."
                            + "Using the truncate method is not allowed. "
                    );
                TruncateDestinationOnce();
                return batch
                    .Where(row =>
                        GetChangeAction(row) == ChangeAction.Insert
                        || GetChangeAction(row) == ChangeAction.Update
                        || GetChangeAction(row) == ChangeAction.Exists
                    )
                    .ToArray();
            };

            DestinationTable.AfterBatchWrite = _ => AddCurrentBatchToDeltaTable();

            LinkLookupToDestinationTable();
            DestinationTable.AddPredecessorCompletion(Lookup.SourceBlock.Completion);
        }

        /// <summary>
        /// Takes the whole batch: the rows passed to <see
        /// cref="DataFlowBatchDestination{TInput}.AfterBatchWrite"/> lack the unchanged and deleted ones.
        /// </summary>
        private void AddCurrentBatchToDeltaTable()
        {
            foreach (var row in _currentBatch)
            {
                if (DeltaMode == DeltaMode.Delta && GetChangeAction(row) == ChangeAction.Delete)
                    _deletedByWrittenBatches.Add(row);
                else
                    DeltaTable.Add(row);
            }
        }

        /// <summary>
        /// Sends the rows to the current input block of <see cref="DestinationTable"/>, which is a new
        /// one each time its batch size changes. The previous block no longer gets any rows.
        /// </summary>
        private void LinkLookupToDestinationTable()
        {
            _destinationTableLink?.Dispose();
            _destinationTableLink = Lookup.SourceBlock.LinkTo(DestinationTable.TargetBlock);
            DataFlowLinker<TInput>.FaultSourceWhenTargetFaults(
                Lookup.SourceBlock,
                DestinationTable.TargetBlock
            );
        }

        private void InitOutputFlow()
        {
            var x = 0;
            OutputSource = new CustomSource<TInput>(
                () => DeltaTable[x++],
                () => x >= DeltaTable.Count
            );

            Completion = CompleteMergeAsync(DestinationTable.Completion);
        }

        /// <summary>
        /// Deletes the missing rows and sends <see cref="DeltaTable"/> to the output once every input
        /// row is written. After a failure only part of the input is known, so a row that has not
        /// arrived cannot be told from a deleted one: nothing is deleted, and the output fails with
        /// the same error. The output does not get the written rows first, because a failed component
        /// drops the rows it has not processed yet; they are available in <see cref="DeltaTable"/>.
        /// </summary>
        private async Task CompleteMergeAsync(Task rowsWritten)
        {
            try
            {
                await rowsWritten.ConfigureAwait(false);
                IdentifyAndDeleteMissingEntries();
                await OutputSource.ExecuteAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                DeltaTable.AddRange(_deletedByWrittenBatches);
                SourceBlock.Fault(e);
                throw;
            }
        }

        private TInput UpdateRowWithDeltaInfo(TInput row)
        {
            if (!_wasTypeInfoInitialized)
                InitTypeInfo();
            if (InputDataDict == null)
                InitInputDataDictionary();
            SetChangeDate(row, DateTime.Now);
            InputDataDict!.TryGetValue(GetUniqueId(row), out TInput find);
            if (DeltaMode == DeltaMode.Delta && GetIsDeletion(row))
            {
                SetDeleteAction(row, find);
            }
            else
            {
                SetInsertUpdateAction(row, find);
            }
            return row;
        }

        private void SetInsertUpdateAction(TInput row, TInput find)
        {
            SetChangeAction(row, ChangeAction.Insert);
            if (find is null)
            {
                return;
            }

            if (AreEqual(row, find))
            {
                SetChangeAction(row, ChangeAction.Exists);
                SetChangeAction(find, ChangeAction.Exists);
            }
            else
            {
                SetChangeAction(row, ChangeAction.Update);
                SetChangeAction(find, ChangeAction.Update);
            }
        }

        private void SetDeleteAction(TInput row, TInput find)
        {
            if (find is null)
            {
                return;
            }

            SetChangeAction(find, ChangeAction.Delete);
            SetChangeAction(row, ChangeAction.Delete);
        }

        private void InitInputDataDictionary()
        {
            InputDataDict = new Dictionary<string, TInput>();
            foreach (var d in InputData)
                InputDataDict.Add(GetUniqueId(d), d);
        }

        private bool _wasTypeInfoInitialized;
        private string _tableName;

        private void InitTypeInfo()
        {
            TypeInfo = new DBMergeTypeInfo(typeof(TInput), MergeProperties);
            _wasTypeInfoInitialized = true;
        }

        private void TruncateDestinationOnce()
        {
            if (WasTruncationExecuted)
                return;
            WasTruncationExecuted = true;
            if (DeltaMode == DeltaMode.NoDeletions)
                return;
            TruncateTableTask.Truncate(ConnectionManager, TableName);
        }

        private void IdentifyAndDeleteMissingEntries()
        {
            if (DeltaMode == DeltaMode.NoDeletions)
                return;
            IEnumerable<TInput> deletions;
            if (DeltaMode == DeltaMode.Delta)
                deletions = InputData
                    .Where(row => GetChangeAction(row) == ChangeAction.Delete)
                    .ToList();
            else
                deletions = InputData.Where(row => GetChangeAction(row) == null).ToList();
            if (!UseTruncateMethod)
                SqlDeleteIds(deletions, ConnectionManager);
            foreach (var row in deletions) //.ForEach(row =>
            {
                SetChangeAction(row, ChangeAction.Delete);
                SetChangeDate(row, DateTime.Now);
            }
            DeltaTable.AddRange(deletions);
            _deletedByWrittenBatches.Clear();
        }

        private void SqlDeleteIds(
            IEnumerable<TInput> rowsToDelete,
            IConnectionManager connectionManager
        )
        {
            var delete = rowsToDelete as TInput[] ?? rowsToDelete?.ToArray();
            if (delete is null or { Length: 0 })
                return;
            var deleteString = delete.Select(row => $"'{GetUniqueId(row)}'");
            var idNames = $"{QB}{IdColumnNames[0]}{QE}";
            if (IdColumnNames.Count > 1)
                idNames = CreateConcatSqlForNames();
            new SqlTask(
                this,
                $@"
            DELETE FROM {TN.QuotedFullName} 
            WHERE {idNames} IN (
            {string.Join(",", deleteString)}
            )"
            )
            {
                DisableLogging = true,
                ConnectionManager = connectionManager,
            }.ExecuteNonQuery();
        }

        private string CreateConcatSqlForNames()
        {
            var result =
                $"CONCAT( {string.Join(",", IdColumnNames.Select(cn => $"{QB}{cn}{QE}"))} )";
            if (ConnectionType == ConnectionManagerType.SQLite)
                result = $" {string.Join("||", IdColumnNames.Select(cn => $"{QB}{cn}{QE}"))} ";
            return result;
        }

        public void Wait() => Completion.Wait();

        /// <summary>
        /// Completes when the rows are written, the missing rows are deleted and the output has all
        /// rows of <see cref="DeltaTable"/>; fails if any of this fails.
        /// </summary>
        public Task Completion { get; private set; }
    }

    /// <summary>
    /// Controls how <see cref="DbMerge{TInput}"/> determines which rows to delete from the
    /// destination, and whether the source itself already carries deletion markers.
    /// </summary>
    public enum DeltaMode
    {
        /// <summary>
        /// Default mode: the source is a full snapshot. Rows present only in the destination (missing
        /// from the source) are deleted.
        /// </summary>
        Full = 0,

        /// <summary>
        /// Like <see cref="Full"/>, but skips truncation and deletion entirely — rows missing from the
        /// source are left untouched in the destination.
        /// </summary>
        NoDeletions = 1,

        /// <summary>
        /// The source is itself a changeset (e.g. from a CDC source), not a full snapshot. Deletions
        /// are recognized via <c>MergeProperties.DeletionProperties</c> rather than by absence from the
        /// source; requires at least one compare column and disallows truncation.
        /// </summary>
        Delta = 2,
    }

    /// <summary>
    /// Configures which properties <see cref="DbMerge{TInput}"/> uses to identify, compare, and mark
    /// rows for deletion. Populated automatically from <c>[IdColumn]</c>/<c>[CompareColumn]</c>/<c>[DeleteColumn]</c>
    /// attributes when not set explicitly.
    /// </summary>
    public class MergeProperties
    {
        /// <summary>
        /// Names of the properties that uniquely identify a row, used to match source and destination rows.
        /// </summary>
        public List<string> IdPropertyNames { get; set; } = new();

        /// <summary>
        /// Names of the properties compared to detect whether a matched row changed (needs updating).
        /// </summary>
        public List<string> ComparePropertyNames { get; set; } = new();

        /// <summary>
        /// Property name/value pairs that mark a source row as a deletion when <see
        /// cref="DeltaMode.Delta"/> is used (property equals value means "delete this row").
        /// </summary>
        public Dictionary<string, object> DeletionProperties { get; set; } = new();
        internal string ChangeActionPropertyName { get; set; } = "ChangeAction";
        internal string ChangeDatePropertyName { get; set; } = "ChangeDate";
    }

    /// <inheritdoc/>
    [PublicAPI]
    public class DbMerge : DbMerge<ExpandoObject>
    {
        // for deserialization purposes
        public DbMerge() { }

        /// <summary>
        /// Creates a new instance with an injected logger.
        /// </summary>
        public DbMerge(ILogger<DbMerge> logger)
            : base(logger) { }

        public DbMerge(string tableName)
            : base(tableName) { }

        public DbMerge(IConnectionManager connectionManager, string tableName)
            : base(connectionManager, tableName) { }

        public DbMerge(string tableName, int batchSize)
            : base(null, tableName, batchSize) { }

        public DbMerge(IConnectionManager connectionManager, string tableName, int batchSize)
            : base(connectionManager, tableName, batchSize) { }
    }
}
