using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Collections.Persisted;
using Seamless.Execution;

namespace Seamless.Database.Query;

internal sealed partial class QueryBinder {
    private BoundScalar BindWindow(FunctionCall function,WindowClause? namedWindows,IReadOnlyList<BindingColumn> columns,
        IReadOnlyList<BindingColumn> outer,List<SqlWindowGroup> windows,ref int windowCount) {
        var name=function.FunctionName.Value.ToUpperInvariant();
        if(!IsAggregate(name)||function.Parameters.Count!=1||function.UniqueRowFilter!=UniqueRowFilter.NotSpecified||
            function.CallTarget is not null||function.WithinGroupClause is not null||function.Collation is not null||
            function.IgnoreRespectNulls.Count>0||function.JsonParameters.Count>0||function.JsonOrderByClause is not null||
            function.WithArrayWrapper||function.TrimOptions is not null) {
            throw Unsupported(function);
        }
        var over=function.OverClause!;
        var partitions=over.Partitions;
        var order=over.OrderByClause;
        var frame=over.WindowFrameClause;
        if(over.WindowName is{} reference) {
            var definition=namedWindows?.WindowDefinition.SingleOrDefault(item=>Equal(item.WindowName.Value,reference.Value));
            if(definition is null||definition.RefWindowName is not null||partitions.Count!=0||order is not null||frame is not null) {
                throw Unsupported(over);
            }
            partitions=definition.Partitions;
            order=definition.OrderByClause;
            frame=definition.WindowFrameClause;
        }
        var mode=ReadWindowMode(over,order,frame,out var preceding);
        var partitionKeys=partitions.Select(item=>this.BindScalar(item,columns,outer,null)).ToArray();
        var orderKeys=order?.OrderByElements.Select(item=>this.BindScalar(item.Expression,columns,outer,null)).ToArray()??[];
        var descending=order?.OrderByElements.Select(item=>item.SortOrder==SortOrder.Descending).ToArray()??[];
        BoundScalar? value=null;
        if(function.Parameters[0] is ColumnReferenceExpression{ColumnType:ColumnType.Wildcard}) {
            if(name is not ("COUNT" or "COUNT_BIG")){throw Unsupported(function);}
        } else {
            value=this.BindScalar(function.Parameters[0],columns,outer,null);
        }
        var type=AggregateType(name,value?.Type??SqlType.Int);
        var position=checked(columns.Count+windowCount++);
        var shape=over.WindowName is{} named?"name:"+named.Value:Text(over);
        var group=windows.Find(item=>item.Shape==shape);
        if(group is null) {
            group=new(shape,partitionKeys,orderKeys,descending,mode,preceding);
            windows.Add(group);
        }
        group.Aggregates.Add((new(name,value,false,type),position));
        return new(type,true,row=>row.Row[position]){IsComputedFloatingPoint=ComputedFloatingAggregate(name,type,value)};
    }

    private static SqlWindowMode ReadWindowMode(OverClause over,OrderByClause? order,WindowFrameClause? frame,out int preceding) {
        preceding=0;
        if(frame is null){return order is null?SqlWindowMode.Partition:SqlWindowMode.RangePrefix;}
        if(order is null){throw Unsupported(over);}
        var start=frame.Top.WindowDelimiterType;
        var end=frame.Bottom?.WindowDelimiterType??WindowDelimiterType.CurrentRow;
        if(start==WindowDelimiterType.UnboundedPreceding&&end==WindowDelimiterType.UnboundedFollowing){return SqlWindowMode.Partition;}
        if(end!=WindowDelimiterType.CurrentRow){throw Unsupported(frame);}
        if(frame.WindowFrameType==WindowFrameType.Range){
            if(start==WindowDelimiterType.UnboundedPreceding){return SqlWindowMode.RangePrefix;}
            if(start==WindowDelimiterType.CurrentRow){return SqlWindowMode.RangePeers;}
        }else{
            if(start==WindowDelimiterType.UnboundedPreceding){return SqlWindowMode.RowsPrefix;}
            if(start==WindowDelimiterType.CurrentRow){return SqlWindowMode.RowsTrailing;}
            if(start==WindowDelimiterType.ValuePreceding&&frame.Top.OffsetValue is IntegerLiteral offset&&
                int.TryParse(offset.Value,out preceding)&&preceding>=0){return SqlWindowMode.RowsTrailing;}
        }
        throw Unsupported(frame);
    }

    private static IEnumerable<object?[]> InitializeWindowRows(IEnumerable<object?[]> rows,int count) {
        foreach(var row in rows) {
            var extended=new object?[checked(row.Length+count)];
            Array.Copy(row,extended,row.Length);
            yield return extended;
        }
    }

    private enum SqlWindowMode { Partition, RowsPrefix, RowsTrailing, RangePrefix, RangePeers }

    private sealed class SqlWindowGroup(string shape,BoundScalar[] partition,BoundScalar[] order,bool[] descending,
        SqlWindowMode mode,int preceding) {
        internal string Shape=>shape;
        internal readonly List<(AggregateBinding Binding,int Position)> Aggregates=[];

        internal IEnumerable<object?[]> Execute(IEnumerable<object?[]> rows,QueryExecution execution,object?[]? outer) {
            var scope=execution.Scope;
            var keys=partition.Concat(order).ToArray();
            var keyTypes=keys.Select(item=>item.Type).ToArray();
            var added=keys.Length+this.Aggregates.Count;
            var sortComparer=new SqlRowComparer(new bool[partition.Length].Concat(descending).ToArray(),keyTypes);
            var partitionComparer=new SqlRowComparer(types:partition.Select(item=>item.Type).ToArray());
            var orderComparer=new SqlRowComparer(types:order.Select(item=>item.Type).ToArray());
            var prepared=rows.Select(Prepare);
            var sorted=keys.Length==0?prepared:SqlBoundedOperators.Sort(execution,prepared,
                row=>row.AsSpan(row.Length-added,keys.Length).ToArray(),sortComparer);
            using var memory=scope.Budget.ReserveMemory(0);
            var codec=new SqlRowCodec();
            var states=NewStates();
            var trailing=new Queue<(object?[] Row,long Bytes)>();
            ScopedBufferedSequence<object?[]>? buffered=null;
            object?[]? previousPartition=null;
            object?[]? previousOrder=null;
            try {
                foreach(var row in sorted) {
                    scope.ThrowIfUnavailable();
                    var keyStart=row.Length-added;
                    var partitionKey=row.AsSpan(keyStart,partition.Length).ToArray();
                    var orderKey=row.AsSpan(keyStart+partition.Length,order.Length).ToArray();
                    var nextPartition=previousPartition is null||partitionComparer.Compare(previousPartition,partitionKey)!=0;
                    var nextPeer=nextPartition||orderComparer.Compare(previousOrder,orderKey)!=0;
                    if(nextPartition||nextPeer&&(mode is SqlWindowMode.RangePrefix or SqlWindowMode.RangePeers)) {
                        foreach(var item in CompleteBuffer()){yield return item;}
                        if(nextPartition||mode==SqlWindowMode.RangePeers){
                            DisposeStates();
                            states=NewStates();
                        }
                    }
                    previousPartition=partitionKey;
                    previousOrder=orderKey;
                    if(mode==SqlWindowMode.RowsTrailing) {
                        if(nextPartition){trailing.Clear();memory.Resize(0);}
                        if(trailing.Count>preceding) {
                            var expired=trailing.Dequeue();
                            memory.Resize(memory.Bytes-expired.Bytes);
                        }
                        if(preceding!=0) {
                            var bytes=Size(row);
                            memory.Resize(checked(memory.Bytes+bytes));
                            trailing.Enqueue((row,bytes));
                        }
                        DisposeStates();
                        states=NewStates();
                        foreach(var previous in trailing){Add(previous.Row);}
                        if(preceding==0){Add(row);}
                        yield return WriteResult(row,Results());
                    }else{
                        Add(row);
                        if(mode==SqlWindowMode.RowsPrefix){yield return WriteResult(row,Results());}
                        else{
                            buffered??=new(scope);
                            buffered.Append(row,Size(row));
                        }
                    }
                }
                foreach(var item in CompleteBuffer()){yield return item;}
            }finally{
                buffered?.Dispose();
                DisposeStates();
            }

            object?[] Prepare(object?[] row){
                var frame=new EvalFrame(row,outer,execution);
                var prepared=new object?[checked(row.Length+added)];
                Array.Copy(row,prepared,row.Length);
                for(var index=0;index<keys.Length;index++){
                    prepared[row.Length+index]=keys[index].Value(frame);
                }
                for(var index=0;index<this.Aggregates.Count;index++){
                    prepared[row.Length+keys.Length+index]=this.Aggregates[index].Binding.Value?.Value(frame);
                }
                return prepared;
            }
            long Size(object?[] row)=>checked(96L+32L*row.Length+4L*codec.GetEncodedLength(row));
            AggregateState[] NewStates()=>this.Aggregates.Select((item,index)=>{
                var binding=item.Binding;
                var offset=this.Aggregates.Count-index;
                if(binding.Value is{} value){binding=binding with{Value=value with{Value=frame=>frame.Row[^offset]}};}
                return new AggregateState(binding,scope,execution.Options);
            }).ToArray();
            void DisposeStates(){foreach(var state in states){state.Dispose();}}
            void Add(object?[] row){
                var frame=new EvalFrame(row,outer,execution);
                foreach(var state in states){state.Add(frame);}
            }
            object?[] Results()=>states.Select(state=>state.Finish()).ToArray();
            object?[] WriteResult(object?[] row,object?[] values){
                var result=row.AsSpan(0,row.Length-added).ToArray();
                for(var i=0;i<values.Length;i++){result[this.Aggregates[i].Position]=values[i];}
                return result;
            }
            IEnumerable<object?[]> CompleteBuffer(){
                if(buffered is null){yield break;}
                var values=Results();
                buffered.Seal();
                foreach(var row in buffered){yield return WriteResult(row,values);}
                buffered.Dispose();
                buffered=null;
            }
        }

    }
}
