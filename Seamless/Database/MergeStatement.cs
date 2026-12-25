using Seamless.Database.Query;

namespace Seamless.Database;

/// <summary>行を照合しながら書き込む表。<see cref="IProcedureExecution.Merge{TRow}"/> から作る。</summary>
public sealed class MergeTarget<TRow>{
    private readonly IMergeExecutor executor;
    internal string Schema{get;}
    internal string Table{get;}
    internal MergeTarget(IMergeExecutor executor,string schema,string table)=>(this.executor,this.Schema,this.Table)=(executor,schema,table);

    /// <summary>照合する相手の行と、合うかを決める条件を渡す。</summary>
    public MergeStatement<TRow,TSource> Using<TSource>([global::Seamless.Linq.UnorderedEnumerable]IEnumerable<TSource> source,Func<TRow,TSource,bool> on){
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(on);
        return new(this.executor,this,source,on,static items=>{
            var all=Enumerable.Range(0,items.Length).ToArray();
            return _=>all;
        });
    }

    /// <summary>照合する相手の行と条件を渡す。先に、キーの等しい相手だけに絞る。条件に合う組は、必ずキーが等しくなければならない。</summary>
    public MergeStatement<TRow,TSource> Using<TSource,TKey>([global::Seamless.Linq.UnorderedEnumerable]IEnumerable<TSource> source,Func<TRow,TKey> rowKey,Func<TSource,TKey> sourceKey,Func<TRow,TSource,bool> on){
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(rowKey);
        ArgumentNullException.ThrowIfNull(sourceKey);
        ArgumentNullException.ThrowIfNull(on);
        return new(this.executor,this,source,on,items=>{
            var groups=Enumerable.Range(0,items.Length).ToLookup(index=>sourceKey(items[index]));
            return row=>groups[rowKey(row)];
        });
    }
}

/// <summary>
/// 相手の行と照合し、合った行、合わない相手、合わない行のそれぞれに決まりを1つずつ行う文。
/// 照合は始めた時の行で1回だけ行い、書く値も書く前の行から求める。決まりは書いた順に見て、最初に合った1つだけを行う。
/// </summary>
public sealed class MergeStatement<TRow,TSource>{
    private const int UpdatedTwice=8672;
    private readonly IMergeExecutor executor;
    private readonly MergeTarget<TRow> target;
    private readonly IEnumerable<TSource> source;
    private readonly Func<TRow,TSource,bool> on;
    private readonly Func<TSource[],Func<TRow,IEnumerable<int>>> candidates;
    internal List<(Func<TRow,TSource,bool>? Condition,(string Property,Func<TRow,TSource,object?> Value)[]? Values)> Matched{get;}=[];
    internal List<(Func<TSource,bool>? Condition,string[] Columns,Func<TSource,object?[]> Values)> NotMatched{get;}=[];
    internal List<(Func<TRow,bool>? Condition,(string Property,Func<TRow,object?> Value)[]? Values)> NotMatchedBySource{get;}=[];

    internal MergeStatement(IMergeExecutor executor,MergeTarget<TRow> target,IEnumerable<TSource> source,Func<TRow,TSource,bool> on,
        Func<TSource[],Func<TRow,IEnumerable<int>>> candidates)=>
        (this.executor,this.target,this.source,this.on,this.candidates)=(executor,target,source,on,candidates);

    /// <summary>相手と合った行の決まりを足す。</summary>
    public MergeMatched<TRow,TSource> WhenMatched(Func<TRow,TSource,bool>? condition=null)=>new(this,condition);
    /// <summary>どの行とも合わない相手の決まりを足す。</summary>
    public MergeNotMatched<TRow,TSource> WhenNotMatched(Func<TSource,bool>? condition=null)=>new(this,condition);
    /// <summary>どの相手とも合わない行の決まりを足す。</summary>
    public MergeNotMatchedBySource<TRow,TSource> WhenNotMatchedBySource(Func<TRow,bool>? condition=null)=>new(this,condition);

    /// <summary>文を実行し、書いた行の数を返す。全部が成功するか、何も変わらないかのどちらかになる。</summary>
    public int Execute(){
        if(this.Matched.Count+this.NotMatched.Count+this.NotMatchedBySource.Count==0){throw new InvalidOperationException("決まりが1つも無い照合は実行できません。");}
        // 相手は、書き込みの取引を始める前に読み終える。
        var items=this.source.ToArray();
        return this.executor.Execute(new(this.target.Schema,this.target.Table,typeof(TRow),
            this.NotMatched.Count!=0,
            this.Matched.Any(static rule=>rule.Values is not null)||this.NotMatchedBySource.Any(static rule=>rule.Values is not null),
            this.Matched.Any(static rule=>rule.Values is null)||this.NotMatchedBySource.Any(static rule=>rule.Values is null),
            [..this.Matched.SelectMany(static rule=>rule.Values??[]).Select(static value=>value.Property)
                .Concat(this.NotMatchedBySource.SelectMany(static rule=>rule.Values??[]).Select(static value=>value.Property)).Distinct(StringComparer.Ordinal)],
            (rows,identify,cancellation)=>this.Match(items,rows,identify,cancellation)));
    }

    // どの行に何をするかと、書く値を、1行も書く前に全部決める。
    private MergeChanges Match(TSource[] items,IEnumerable<object> rows,Func<object,string> identify,CancellationToken cancellation){
        var used=new bool[items.Length];
        var candidates=this.candidates(items);
        var changes=new MergeChanges();
        foreach(var boxed in rows){
            cancellation.ThrowIfCancellationRequested();
            var row=(TRow)boxed;
            var found=false;
            (string Property,object? Value)[]? values=null;
            var chosen=false;
            foreach(var index in candidates(row)){
                var item=items[index];
                if(!this.on(row,item)){continue;}
                found=used[index]=true;
                var number=this.Matched.FindIndex(rule=>rule.Condition?.Invoke(row,item)!=false);
                if(number<0){continue;}
                var rule=this.Matched[number];
                // 2回とも消すだけなら、1回と同じ。
                if(chosen&&(values is not null||rule.Values is not null)){
                    throw new SqlQueryException("The MERGE statement attempted to UPDATE or DELETE the same row more than once. This happens when a target row matches more than one source row. A MERGE statement cannot UPDATE/DELETE the same row of the target table multiple times. Refine the ON clause to ensure a target row matches at most one source row, or use the GROUP BY clause to group the source rows.",UpdatedTwice);
                }
                chosen=true;
                values=rule.Values is null?null:Array.ConvertAll(rule.Values,value=>(value.Property,value.Value(row,item)));
            }
            if(!found&&this.NotMatchedBySource.FindIndex(rule=>rule.Condition?.Invoke(row)!=false) is>=0 and var other){
                chosen=true;
                values=this.NotMatchedBySource[other].Values is{} assignments?Array.ConvertAll(assignments,value=>(value.Property,value.Value(row))):null;
            }
            if(!chosen){continue;}
            if(values is null){changes.Deleted.Add(identify(row!));}
            else{changes.Updated.Add(identify(row!),values);}
        }
        for(var index=0;index<items.Length;index++){
            var item=items[index];
            if(used[index]||this.NotMatched.FindIndex(rule=>rule.Condition?.Invoke(item)!=false) is not(>=0 and var number)){continue;}
            changes.Inserted.Add((this.NotMatched[number].Columns,this.NotMatched[number].Values(item)));
        }
        return changes;
    }
}

/// <summary>相手と合った行にすること。</summary>
public sealed class MergeMatched<TRow,TSource>{
    private readonly MergeStatement<TRow,TSource> statement;
    private readonly Func<TRow,TSource,bool>? condition;
    internal MergeMatched(MergeStatement<TRow,TSource> statement,Func<TRow,TSource,bool>? condition)=>(this.statement,this.condition)=(statement,condition);
    /// <summary>行を消す。</summary>
    public MergeStatement<TRow,TSource> Delete(){
        this.statement.Matched.Add((this.condition,null));
        return this.statement;
    }
    /// <summary>行の列を変える。列名には C# のプロパティ名を指定する。</summary>
    public MergeStatement<TRow,TSource> Update(params (string Property,Func<TRow,TSource,object?> Value)[] values){
        if(values.Length==0){throw new ArgumentException("変える列が必要です。",nameof(values));}
        this.statement.Matched.Add((this.condition,values));
        return this.statement;
    }
}

/// <summary>どの行とも合わない相手にすること。</summary>
public sealed class MergeNotMatched<TRow,TSource>{
    private readonly MergeStatement<TRow,TSource> statement;
    private readonly Func<TSource,bool>? condition;
    internal MergeNotMatched(MergeStatement<TRow,TSource> statement,Func<TSource,bool>? condition)=>(this.statement,this.condition)=(statement,condition);
    /// <summary>相手から行を作って足す。列名は、データベースでの名前を指定する。値は、列が2つ以上なら値の組、1つならその値そのもの。</summary>
    public MergeStatement<TRow,TSource> Insert<TValues>(string[] columns,Func<TSource,TValues> values){
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(values);
        if(RowValues<TValues>.Count!=columns.Length){throw new ArgumentException("列と値の数が違います。",nameof(values));}
        this.statement.NotMatched.Add((this.condition,columns,item=>RowValues<TValues>.Read(values(item))));
        return this.statement;
    }
}

/// <summary>どの相手とも合わない行にすること。</summary>
public sealed class MergeNotMatchedBySource<TRow,TSource>{
    private readonly MergeStatement<TRow,TSource> statement;
    private readonly Func<TRow,bool>? condition;
    internal MergeNotMatchedBySource(MergeStatement<TRow,TSource> statement,Func<TRow,bool>? condition)=>(this.statement,this.condition)=(statement,condition);
    /// <summary>行を消す。</summary>
    public MergeStatement<TRow,TSource> Delete(){
        this.statement.NotMatchedBySource.Add((this.condition,null));
        return this.statement;
    }
    /// <summary>行の列を変える。列名には C# のプロパティ名を指定する。</summary>
    public MergeStatement<TRow,TSource> Update(params (string Property,Func<TRow,object?> Value)[] values){
        if(values.Length==0){throw new ArgumentException("変える列が必要です。",nameof(values));}
        this.statement.NotMatchedBySource.Add((this.condition,values));
        return this.statement;
    }
}

internal interface IMergeExecutor{
    int Execute(ProcedureMerge merge);
}

/// <summary>照合して書き込む文。Match は、いまの行から、何をするかを決める。</summary>
internal sealed record ProcedureMerge(string Schema,string Table,Type RowType,bool Inserts,bool Updates,bool Deletes,string[] UpdatedProperties,
    Func<IEnumerable<object>,Func<object,string>,CancellationToken,MergeChanges> Match);

/// <summary>照合で決まった書き込み。行は、値から作った印で表す。</summary>
internal sealed class MergeChanges{
    internal HashSet<string> Deleted{get;}=new(StringComparer.Ordinal);
    internal Dictionary<string,(string Property,object? Value)[]> Updated{get;}=new(StringComparer.Ordinal);
    internal List<(string[] Columns,object?[] Values)> Inserted{get;}=[];
}
