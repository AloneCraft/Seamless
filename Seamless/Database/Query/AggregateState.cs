using Seamless.Execution;
using Seamless.Collections.Persisted;
using Seamless.Linq;
namespace Seamless.Database.Query;
/// <summary>1つの集計の途中の値。行を持たない。重複を除く集計では、除いた後の値だけを渡す。</summary>
internal struct AggregateValue{
    private long count;
    private object? value;
    internal void Add(AggregateBinding binding,EvalFrame frame){
        if(AggregateValue.TryRead(binding,frame,out var item)){
            this.Add(binding,item);
        }else{
        }
    }
    /// <summary>行から、集計する値を読む。値が NULL の行は集計しない。</summary>
    internal static bool TryRead(AggregateBinding binding,EvalFrame frame,out object? item){
        if(binding.Value is null){
            item=null;
            return true;
        }else{
            item=binding.Value.Value(frame);
            return item is not null;
        }
    }
    internal void Add(AggregateBinding binding,object? item){
        this.count=checked(this.count+1);
        switch(binding.Name){
            case "COUNT":
            case "COUNT_BIG":
                return;
            case "SUM":
            case "AVG":
                if(this.value is null){
                    this.value=SqlValues.ConvertTo(item,binding.Type);
                }else{
                    this.value=SqlValues.Binary(this.value,item,SqlBinaryOperator.Add,binding.Type);
                }
                return;
            case "MIN":
                if(this.value is null||SqlValues.CompareValue(item,this.value,binding.Type)<0){
                    this.value=item;
                }else{
                }
                return;
            case "MAX":
                if(this.value is null||SqlValues.CompareValue(item,this.value,binding.Type)>0){
                    this.value=item;
                }else{
                }
                return;
        }
    }
    internal readonly object? Finish(AggregateBinding binding){
        if(binding.Name=="COUNT"){
            return checked((int)this.count);
        }else if(binding.Name=="COUNT_BIG"){
            return this.count;
        }else if(this.value is null){
            return null;
        }else if(binding.Name=="AVG"){
            return SqlValues.Binary(this.value,this.count,SqlBinaryOperator.Divide,binding.Type);
        }else{
            return this.value;
        }
    }
}
/// <summary>1つの集計。重複を除く集計では、値を一時ファイルへ書き、最後に並べて同じ値を1つにする。</summary>
internal sealed class AggregateState:IDisposable{
    private readonly AggregateBinding binding;
    private readonly ExecutionScope scope;
    private readonly ExecutionOptions? options;
    private readonly ScopedStoredSequence<object?[]>? distinct;
    private AggregateValue value;
    internal AggregateState(AggregateBinding binding,ExecutionScope scope,ExecutionOptions? options=null){
        this.binding=binding;
        this.scope=scope;
        this.options=options;
        if(binding.Distinct){
            this.distinct=new(scope);
        }else{
        }
        scope.Own(this);
    }
    internal void Add(EvalFrame frame){
        if(this.distinct is null){
            this.value.Add(this.binding,frame);
        }else if(AggregateValue.TryRead(this.binding,frame,out var item)){
            this.distinct.Append([item]);
        }else{
        }
    }
    internal object? Finish(){
        if(this.distinct is not null){
            this.distinct.Seal();
            object?[]? previous=null;
            var comparer=new SqlRowComparer(types:[this.binding.Value?.Type??this.binding.Type]);
            var execution=new QueryExecution(this.scope,new global::System.Collections.Generic.Dictionary<string,object?>(),this.options);
            foreach(var item in SqlBoundedOperators.Sort(execution,this.distinct,static row=>row,comparer)){
                if(previous is null||comparer.Compare(previous,item)!=0){
                    this.value.Add(this.binding,item[0]);
                    previous=item;
                }else{
                }
            }
        }else{
        }
        return this.value.Finish(this.binding);
    }
    public void Dispose(){
        this.distinct?.Dispose();
        this.scope.Release(this);
    }
}
