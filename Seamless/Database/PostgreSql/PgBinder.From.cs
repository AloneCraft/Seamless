using System.Globalization;
using Google.Protobuf;
using Seamless.Database.SqlTranslation;
using Pg=PgSqlParser;

namespace Seamless.Database.PostgreSql;

internal sealed partial class PgBinder{
    // 名前で読める列。使われるまでは読まない。型の無い列でも、使わなければ困らない。
    private sealed class Visible(string name,Func<int,PgValue> read){
        internal string Name=>name;
        internal PgValue Read(int location)=>read(location);
        internal Visible Renamed(string other)=>new(other,read);
        internal Visible From(Visible other)=>new(name,other.Read);
    }
    // FROM に書いた1つの名前と、その列。
    private sealed record Range(string Alias,string Schema,IReadOnlyList<Visible> Columns);
    /// <summary>FROM のある部分までで見える名前。</summary>
    /// <param name="Columns">表の名前を付けずに読める列。* の並びもこの順。USING でまとめた列は、1つになって先頭に来る。</param>
    /// <param name="Outer">ここに無い名前を次に探す所。LATERAL の中から見える、左側の表。</param>
    private sealed record Scope(IReadOnlyList<Range> Ranges,IReadOnlyList<Visible> Columns,Scope? Outer=null){
        internal static Scope Empty{get;}=new([],[]);
        internal Scope With(Scope next)=>new([..this.Ranges,..next.Ranges],[..this.Columns,..next.Columns]);
    }
    /// <summary>FROM の一部分。</summary>
    /// <param name="From">読む行。左の1行にいつも1行が対応するときは null。</param>
    /// <param name="On">左側と結ぶときの条件。</param>
    /// <param name="NullSafe">外部結合で相手が無いとき、列をそのまま読めば NULL になるか。</param>
    private sealed record Part(BoundFrom? From,Scope Names,BoundExpression? On=null,bool NullSafe=true);
    private readonly Dictionary<BoundScope,Scope> names=new(ReferenceEqualityComparer.Instance);

    private T Within<T>(BoundScope scope,Scope visible,Func<T> bind){
        var before=this.names.GetValueOrDefault(scope);
        this.names[scope]=visible;
        try{return bind();}finally{
            if(before is null){this.names.Remove(scope);}else{this.names[scope]=before;}
        }
    }
    private Scope Named(RowBinding row){
        Visible[] columns=[..row.Relation.Columns.Select(column=>new Visible(column.Name,location=>this.Column(row,column,location)))];
        return new([new(row.Alias,row.Relation.Schema,columns)],columns);
    }
    private static BoundExpression And(BoundExpression? left,BoundExpression right)=>left is null?right:new BoundLogical('&',left,right);

    // FROM の全部。使える名前を scope に覚える。
    private BoundFrom Sources(IEnumerable<Pg.Node> items,BoundScope scope,out BoundExpression? condition){
        BoundFrom? from=null;
        condition=null;
        var visible=Scope.Empty;
        foreach(var item in items){
            var next=this.From(item,scope,visible);
            if(next.On is not null&&(from is null||next.From is null)){condition=And(condition,next.On);}
            if(next.From is not null){from=from is null?next.From:new BoundJoinFrom(from,next.From,next.On is null?JoinKind.Cross:JoinKind.Inner){Condition=next.On};}
            visible=visible.With(next.Names);
        }
        this.names[scope]=visible;
        return from??new BoundUnitFrom();
    }
    /// <param name="left">LATERAL の中から読める、左側の名前。</param>
    private Part From(Pg.Node node,BoundScope scope,Scope left)=>this.Nested(()=>{
        switch(node.NodeCase){
            case Pg.Node.NodeOneofCase.RangeVar:{
                var table=this.Table(node.RangeVar,scope);
                return new Part(table,this.Named(table is BoundDerivedFrom derived?derived.Row:((BoundTableFrom)table).Row));
            }
            case Pg.Node.NodeOneofCase.RangeSubselect:{
                var derived=node.RangeSubselect;
                var (alias,columns)=(derived.Alias?.Aliasname??"",Names(derived.Alias));
                if(derived.Lateral){return this.Lateral(derived.Subquery.SelectStmt,alias,columns,scope,left);}
                return this.Whole(this.Bind(derived.Subquery.SelectStmt,scope.Outer),alias,columns,scope);
            }
            case Pg.Node.NodeOneofCase.JoinExpr:{
                var join=node.JoinExpr;
                var part=join.Jointype==Pg.JoinType.JoinFull?this.Full(join,scope):this.Join(join,scope,left);
                var names=part.Names;
                if(join.JoinUsingAlias is{} shared){names=names with{Ranges=[..names.Ranges,new(shared.Aliasname,"",[..names.Columns.Take(this.Shared(join,names).Length)])]};}
                if(join.Alias is{} whole){
                    // 結合の全体に名前を付けると、中の表の名前は見えなくなる。
                    var renamed=Names(whole);
                    Visible[] columns=[..names.Columns.Select((column,index)=>index<renamed.Length?column.Renamed(renamed[index]):column)];
                    names=new([new(whole.Aliasname,"",columns)],columns);
                }
                return part with{Names=names};
            }
            case Pg.Node.NodeOneofCase.RangeFunction:return this.Listed(node.RangeFunction,scope);
            default:throw this.Unsupported(-1,"FROM の中のこの形は、変換できません。");
        }
    });
    private Part Whole(BoundQuery query,string alias,string[] columns,BoundScope scope){
        var derived=this.Derived(query,alias,columns,scope);
        return new(derived,this.Named(derived.Row));
    }

    // ---- 結合 ----
    private Part Join(Pg.JoinExpr join,BoundScope scope,Scope outer){
        var left=this.From(join.Larg,scope,outer);
        if(left.On is not null||left.From is null){throw this.Unsupported(-1,"結合の左側の LATERAL は、変換できません。");}
        var right=this.From(join.Rarg,scope,join.Jointype==Pg.JoinType.JoinRight?outer:outer.With(left.Names));
        var names=this.Merged(join,left.Names,right.Names,out var condition);
        if(join.Quals is{} quals){condition=this.Within(scope,left.Names.With(right.Names) with{Outer=outer},()=>this.Condition(quals,scope));}
        // ON true は、条件が無いのと同じ。
        var always=join.Quals is{AConst:{ValCase:Pg.A_Const.ValOneofCase.Boolval,Boolval.Boolval:true}};
        if(join.Jointype==Pg.JoinType.JoinInner){
            var on=always||condition is null?right.On:right.On is null?condition:And(right.On,condition);
            // 左の1行にいつも1行が対応するなら、結合ではなく、左の行を絞る条件になる。
            if(right.From is null){return new(on is null?left.From:this.Filtered(left.From,on,scope),names);}
            return new(new BoundJoinFrom(left.From,right.From,on is null?JoinKind.Cross:JoinKind.Inner){Condition=on},names);
        }
        if(right.From is null){
            if(always&&right.NullSafe&&join.Jointype==Pg.JoinType.JoinLeft){return new(left.From,names);}
            throw this.Unsupported(-1,"この形の LATERAL の外部結合は、変換できません。ON true と書いた物だけを変換できます。");
        }
        if(!right.NullSafe){throw this.Unsupported(-1,"LATERAL の外部結合は、中の表の列をそのまま返す形だけを変換できます。");}
        if(right.On is not null){condition=always||condition is null?right.On:And(right.On,condition);}
        // 右外部結合は、左右を入れ替えた左外部結合と同じ。
        return new(join.Jointype==Pg.JoinType.JoinRight?new BoundJoinFrom(right.From,left.From,JoinKind.Left){Condition=condition}:new BoundJoinFrom(left.From,right.From,JoinKind.Left){Condition=condition},names);
    }
    // 左の行だけを見る条件。1行だけの表と結んで、結合の条件として書く。
    private BoundJoinFrom Filtered(BoundFrom from,BoundExpression condition,BoundScope scope){
        var one=new BoundSelect(new(null),new BoundUnitFrom());
        one.SelectItems.Add(new("one",Integer(1)));
        this.types[one]=[PgType.Int4];
        return new(from,this.Derived(one,"",[],scope),JoinKind.Inner){Condition=condition};
    }
    // USING と NATURAL でまとめる列の名前。
    private string[] Shared(Pg.JoinExpr join,Scope left,Scope? right=null)=>!join.IsNatural?[..join.UsingClause.Select(static name=>name.String.Sval)]
        :right is null?[]:[..left.Columns.Select(static column=>column.Name).Where(name=>right.Columns.Any(column=>column.Name==name)).Distinct()];
    // 結合した後に見える名前と、USING の条件。
    private Scope Merged(Pg.JoinExpr join,Scope left,Scope right,out BoundExpression? condition){
        condition=null;
        var both=left.With(right);
        var shared=this.Shared(join,left,right);
        if(shared.Length==0){return both;}
        var merged=new List<Visible>();
        var used=new HashSet<Visible>();
        foreach(var name in shared){
            var (a,b)=(One(left,name),One(right,name));
            used.Add(a);
            used.Add(b);
            condition=And(condition,this.Compare("=",a.Read(-1),b.Read(-1),-1));
            merged.Add(new(name,location=>{
                var (x,y)=(a.Read(location),b.Read(location));
                if(join.Jointype==Pg.JoinType.JoinFull){return new(new BoundCoalesce(this.Common([x,y],location,out var type),type.Descriptor),type);}
                var common=this.Common(x.Type,y.Type,location);
                // 外部結合では、必ず行がある側の値になる。
                return this.Cast(join.Jointype==Pg.JoinType.JoinRight||join.Jointype==Pg.JoinType.JoinInner&&x.Type!=common&&y.Type==common?y:x,common,location);
            }));
        }
        return both with{Columns=[..merged,..both.Columns.Where(column=>!used.Contains(column))]};

        Visible One(Scope side,string name)=>side.Columns.Where(column=>column.Name==name).Take(2).ToArray() is [var only]?only:throw this.Unsupported(-1,$"USING の列 {name} が、どの表の列か決まりません。");
    }
    // 完全外部結合は、左外部結合の行に、相手の無い右の行を足した物。両側を2回ずつ読む。
    private Part Full(Pg.JoinExpr join,BoundScope scope){
        var matched=new BoundScope(scope.Outer);
        var (left,right)=(this.From(join.Larg,matched,Scope.Empty),this.From(join.Rarg,matched,Scope.Empty));
        var alone=new BoundScope(scope.Outer);
        var other=this.From(join.Rarg,alone,Scope.Empty);
        var inner=new BoundScope(scope.Outer);
        var hidden=this.From(join.Larg,inner,Scope.Empty);
        if(left.From is null||right.From is null||other.From is null||hidden.From is null){throw this.Unsupported(-1,"FULL JOIN の中の LATERAL は、変換できません。");}
        var (a,b)=(this.Needed(left.Names),this.Needed(right.Names));
        var first=this.Listing(matched,new BoundJoinFrom(left.From,right.From,JoinKind.Left){Condition=On(left.Names,right.Names,matched)},[..a.Values,..b.Values]);
        // 左の表を1列多い派生表にして、相手が無かったことを、その列の NULL で見分ける。
        var (c,d)=(this.Needed(hidden.Names),this.Needed(other.Names));
        var marked=this.Derived(this.Listing(inner,hidden.From,[..c.Values,new(Integer(1),PgType.Int4)]),"",[],alone);
        var lefts=c.Map(hidden.Names,this.Reads(marked.Row,0));
        var second=this.Listing(alone,new BoundJoinFrom(other.From,marked,JoinKind.Left){Condition=On(lefts,other.Names,alone)},
            // 相手が無い行では、左の表の列は全部 NULL になる。
            [..this.Reads(marked.Row,0).Take(c.Values.Length).Select(static column=>column.Read(-1)),..d.Values]);
        second.Where=new BoundIsNull(this.Reads(marked.Row,c.Values.Length).First().Read(-1).Expression,false);
        var whole=this.Derived(this.Remember(new BoundSetQuery(first,second,SetOperation.Union,true),[..this.types[first]]),"",[],scope);
        var names=this.Merged(join,a.Map(left.Names,this.Reads(whole.Row,0)),b.Map(right.Names,this.Reads(whole.Row,a.Values.Length)),out _);
        return new(whole,names);

        BoundExpression? On(Scope x,Scope y,BoundScope at){
            this.Merged(join,x,y,out var condition);
            return join.Quals is{} quals?this.Within(at,x.With(y),()=>this.Condition(quals,at)):condition;
        }
    }
    private BoundSelect Listing(BoundScope scope,BoundFrom from,PgValue[] values){
        BoundTree.AssignPaths(from,[],false);
        var select=new BoundSelect(scope,from);
        select.SelectItems.AddRange(values.Select((value,index)=>new BoundSelectItem($"c{index+1}",value.Expression)));
        this.types[select]=[..values.Select(static value=>value.Type)];
        return select;
    }
    private IEnumerable<Visible> Reads(RowBinding row,int skip)=>row.Relation.Columns.Skip(skip).Select(column=>new Visible(column.Name,location=>this.Column(row,column,location)));
    // 包んだ派生表へ渡す列。
    private sealed record Carried(Visible[] Columns,PgValue[] Values){
        // 名前はそのままにして、読む所だけを派生表の列へ替える。
        internal Scope Map(Scope names,IEnumerable<Visible> reads){
            var map=this.Columns.Zip(reads).ToDictionary(static pair=>pair.First,static pair=>pair.Second);
            Visible[] Replace(IEnumerable<Visible> columns)=>[..columns.Select(column=>map.TryGetValue(column,out var read)?column.From(read):column)];
            var ranges=names.Ranges.Select(range=>(Old:range.Columns,New:range with{Columns=Replace(range.Columns)})).ToArray();
            // 同じ列は、どちらの並びからでも同じ物として見つかるようにする。
            var replaced=ranges.SelectMany(static pair=>pair.Old.Zip(pair.New.Columns)).DistinctBy(static pair=>pair.First)
                .ToDictionary(static pair=>pair.First,static pair=>pair.Second);
            return new([..ranges.Select(static pair=>pair.New)],[..names.Columns.Select(column=>replaced.TryGetValue(column,out var known)?known:Replace([column])[0])]);
        }
    }
    // 文の中に名前が出てくる列だけを選ぶ。変換できない型の列は、使う所で断るために残しておく。
    private Carried Needed(Scope names){
        var mentioned=this.whole is{} statement?Mentioned(statement):null;
        var columns=names.Ranges.SelectMany(static range=>range.Columns).Concat(names.Columns).Distinct()
            .Where(column=>mentioned is null||mentioned.Contains(column.Name));
        var found=new List<(Visible,PgValue)>();
        foreach(var column in columns){
            try{found.Add((column,column.Read(-1)));}catch(TranslationUnsupportedException){}
        }
        return new([..found.Select(static pair=>pair.Item1)],[..found.Select(static pair=>pair.Item2)]);
    }
    // 文の中に出てくる名前。* があれば null。
    private static HashSet<string>? Mentioned(IMessage statement){
        var found=new HashSet<string>(StringComparer.Ordinal);
        foreach(var part in PgSyntax.Parts(statement)){
            if(part is Pg.A_Star or Pg.JoinExpr{IsNatural:true}){return null;}
            if(part is Pg.String name){found.Add(name.Sval);}
        }
        return found;
    }
    // ---- LATERAL ----
    private Part Lateral(Pg.SelectStmt query,string alias,string[] columns,BoundScope scope,Scope left){
        if(left.Ranges.Count==0||!this.Uses(query,scope,left)){return this.Whole(this.Bind(query,scope.Outer),alias,columns,scope);}
        if(query.ValuesLists.Count>0&&query is{SortClause.Count:0,LimitCount:null,LimitOffset:null,WithClause:null}){return this.Numbered(query,alias,columns,scope,left);}
        if(query is not{Op:Pg.SetOperation.SetopNone,WithClause:null,DistinctClause.Count:0,GroupClause.Count:0,HavingClause:null,ValuesLists.Count:0,LimitOffset:null,LockingClause.Count:0,WindowClause.Count:0}){
            throw this.Unsupported(-1,"LATERAL の中の WITH、UNION、DISTINCT、GROUP BY、OFFSET は、変換できません。");
        }
        if(query.LimitCount is null){
            var before=this.aggregates;
            this.aggregates=0;
            try{
                if(this.Inlined(query,alias,columns,scope,left) is{} inlined){return inlined;}
            }finally{this.aggregates=before;}
        }
        // 集約だけの問い合わせは、いつも1行になる。列の1つずつを、値を1つ返す副問い合わせとして読む。
        var single=this.Within(scope,left,()=>this.Bind(query,scope)) as BoundSelect;
        if(single is{HasAggregates:true,Top:null}){return new(null,Values(single));}
        if(single is{HasAggregates:false,Top:{} top}&&query.LimitCount?.AConst?.Ival?.Ival==1){
            if(!IsUnique(single,top)){throw this.Unsupported(-1,"LATERAL の中の LIMIT 1 は、同じ順の行が2つ以上ありうるため、変換できません。ORDER BY の最後に主キーの列を書くと、変換できます。");}
            // 行が無ければ、内部結合では左の行も消える。
            return new(null,Values(single),new BoundExists(this.Simple(single,exists:true),false));
        }
        throw this.Unsupported(-1,"LATERAL の中の LIMIT は、主キーまで並べた LIMIT 1 だけを変換できます。");

        Scope Values(BoundSelect select){
            var types=this.types[select];
            Visible[] read=[..select.SelectItems.Select((item,index)=>{
                var one=new BoundSelect(select.Scope,select.From){Where=select.Where,HasAggregates=select.HasAggregates,Top=select.Top};
                one.SelectItems.Add(item);
                this.types[one]=[types[index]];
                var value=new PgValue(new BoundScalarSubquery(this.Simple(one),types[index].Descriptor),types[index]);
                return new Visible(index<columns.Length?columns[index]:item.Name,_=>value);
            })];
            return new([new(alias,"",read)],read);
        }
        // 並べ替えのキーが主キーを全部含めば、先頭の行は1つに決まる。
        static bool IsUnique(BoundSelect select,BoundTop top)=>select.From is BoundTableFrom{Row:{LocalSource:null,Relation:{IsView:false,PrimaryKey:{Count:>0} keys}} row}
            &&keys.All(key=>top.Order.Any(item=>item.Key is BoundColumn column&&ReferenceEquals(column.Row,row)&&column.Column.Name==key));
    }
    // 中の表を、外側の FROM へじかに書いた形にする。集約があれば null。
    private Part? Inlined(Pg.SelectStmt query,string alias,string[] columns,BoundScope scope,Scope left){
        BoundFrom? from=null;
        BoundExpression? condition=null;
        var inside=Scope.Empty;
        foreach(var item in query.FromClause){
            var next=this.From(item,scope,left.With(inside));
            if(next.On is not null){condition=And(condition,next.On);}
            if(next.From is not null){from=from is null?next.From:new BoundJoinFrom(from,next.From,JoinKind.Cross);}
            inside=inside.With(next.Names);
        }
        return this.Within(scope,inside with{Outer=left},()=>{
            if(query.WhereClause is{} where){condition=And(condition,this.Condition(where,scope));}
            var read=new List<Visible>();
            var plain=true;
            foreach(var node in query.TargetList){
                var target=node.ResTarget;
                if(target.Val is{ColumnRef:{} reference}&&reference.Fields[^1].AStar is not null){
                    foreach(var column in this.Star(reference,scope)){Add(column.Name,column.Read(reference.Location));}
                    continue;
                }
                Add(target.Name.Length>0?target.Name:this.NameOf(target.Val),this.Known(this.Value(target.Val,scope)));
            }
            if(this.aggregates>0){return null;}
            return new Part(from,new([new(alias,"",read)],read),condition,plain);

            void Add(string name,PgValue value){
                var expression=value.Expression;
                while(expression is BoundConvert convert){expression=convert.Operand;}
                plain&=from is not null&&expression is BoundColumn column&&BoundTree.RowsUnder(from).Contains(column.Row);
                read.Add(new(read.Count<columns.Length?columns[read.Count]:name,_=>value));
            }
        });
    }
    // 左側の列を使う VALUES は、行の番号だけの表と結び、値は番号で選ぶ。
    private Part Numbered(Pg.SelectStmt query,string alias,string[] columns,BoundScope scope,Scope left){
        var before=this.aggregates;
        var rows=this.Within(scope,left,()=>this.ValueRows(query,scope));
        if(this.aggregates!=before){throw this.Unsupported(-1,"VALUES の中の集約は、変換できません。");}
        var numbers=this.Derived(this.List([..Enumerable.Range(1,rows.Length).Select(static number=>new[]{Whole(number,PgType.Int4)})],[PgType.Int4],["number"]),"",[],scope);
        var number=this.Reads(numbers.Row,0).First().Read(-1).Expression;
        Visible[] read=[..Enumerable.Range(0,rows[0].Length).Select(index=>{
            var values=this.Common([..rows.Select(row=>row[index])],-1,out var type);
            PgValue value=new(new BoundCase([..values.Select((item,at)=>((BoundExpression)new BoundComparison("Equal",number,Integer(at+1),null),item))],null,type.Descriptor),type);
            return new Visible(index<columns.Length?columns[index]:$"column{index+1}",_=>value);
        })];
        return new(numbers,new([new(alias,"",read)],read),null,false);
    }
    // LATERAL と書いてあっても、左側の表を使わなければ、ふつうの派生表と同じ。
    private bool Uses(Pg.SelectStmt query,BoundScope scope,Scope left){
        var used=false;
        Scope Watched(Scope names){
            var map=names.Ranges.SelectMany(static range=>range.Columns).Concat(names.Columns).Distinct()
                .ToDictionary(static column=>column,column=>new Visible(column.Name,location=>{
                    used=true;
                    return column.Read(location);
                }));
            return new([..names.Ranges.Select(range=>range with{Columns=[..range.Columns.Select(column=>map[column])]})],[..names.Columns.Select(column=>map[column])],names.Outer is{} outer?Watched(outer):null);
        }
        var (warnings,aggregates)=(this.Warnings.Count,this.aggregates);
        try{this.Within(scope,Watched(left),()=>this.Bind(query,scope));}
        catch(TranslationUnsupportedException) when(used){}
        finally{
            this.Warnings.RemoveRange(warnings,this.Warnings.Count-warnings);
            this.aggregates=aggregates;
        }
        return used;
    }

    // ---- 値の並び ----
    // VALUES の行。
    private PgValue[][] ValueRows(Pg.SelectStmt query,BoundScope scope){
        PgValue[][] rows=[..query.ValuesLists.Select(row=>row.List.Items.Select(item=>this.Value(item,scope)).ToArray())];
        if(rows.Any(row=>row.Length!=rows[0].Length)){throw this.Unsupported(-1,"VALUES の行で、値の数が違います。");}
        return rows;
    }
    // VALUES の列の型は、全部の行の値から1つに決まる。
    private BoundQuery Values(Pg.SelectStmt query,BoundScope? outer){
        var before=this.aggregates;
        this.aggregates=0;
        var rows=this.ValueRows(query,new(outer));
        if(this.aggregates>0){throw this.Unsupported(-1,"VALUES の中の集約は、変換できません。");}
        this.aggregates=before;
        PgType[] types=[..Enumerable.Range(0,rows[0].Length).Select(index=>{
            this.Common([..rows.Select(row=>row[index])],-1,out var type);
            return type;
        })];
        return this.List(rows,types,[..types.Select(static (_,index)=>$"column{index+1}")]);
    }
    // 決まった行の並びを、1行ずつの SELECT を UNION ALL でつないだ形にする。
    private BoundQuery List(PgValue[][] rows,PgType[] types,string[] names)=>this.Union([..rows.Select(row=>{
        var select=new BoundSelect(new(null),new BoundUnitFrom());
        for(var index=0;index<types.Length;index++){select.SelectItems.Add(new(names[index],this.Cast(row[index],types[index],-1).Expression));}
        return this.Remember(select,types);
    })],types);
    // FROM に書いた関数。行が前もって決まる物だけを、値の並びにする。
    private const int SeriesLimit=1000;
    private Part Listed(Pg.RangeFunction source,BoundScope scope){
        if(source.IsRowsfrom||source.Coldeflist.Count>0||source.Functions is not [{List.Items:[{FuncCall:{} call},..]}]
            ||call.Args.Any(static argument=>argument.NamedArgExpr is not null)||call.AggOrder.Count>0||call.AggFilter is not null||call.FuncVariadic||call.Over is not null){
            throw this.Unsupported(-1,"FROM の中のこの形の関数は、変換できません。");
        }
        string[] parts=[..call.Funcname.Select(static part=>part.String.Sval)];
        var name=parts[^1];
        if(parts.Length>1&&parts[0]!="pg_catalog"||name is not("generate_series" or "unnest")){throw this.Unsupported(call.Location,$"FROM の中の関数 {name} は、変換できません。");}
        var (values,type)=name=="unnest"?this.Unnested(call):this.Series(call);
        var alias=source.Alias?.Aliasname??name;
        var names=Names(source.Alias);
        // 1列だけを返す関数では、表に付けた名前が、列の名前にもなる。
        string[] columns=source.Ordinality?[names.Length>0?names[0]:alias,names.Length>1?names[1]:"ordinality"]:[names.Length>0?names[0]:alias];
        PgType[] types=source.Ordinality?[type,PgType.Int8]:[type];
        PgValue[][] rows=[..values.Select((value,index)=>source.Ordinality?new[]{value,Whole(index+1,PgType.Int8)}:[value])];
        if(rows.Length>0){return this.Whole(this.List(rows,types,columns),alias,columns,scope);}
        // 行が無いときは、条件が成り立たない1行で書く。
        var none=(BoundSelect)this.List([[..types.Select(static type=>new PgValue(new BoundLiteral($"({SqlTypeRules.ClrType(type.Descriptor)})null",type.Descriptor),type))]],types,columns);
        none.Where=new BoundComparison("NotEqual",True,True,null);
        return this.Whole(none,alias,columns,scope);
    }
    private (PgValue[] Values,PgType Type) Unnested(Pg.FuncCall call){
        if(call.Args is not [var array]){throw this.Unsupported(call.Location,"引数が2つ以上の unnest は、変換できません。");}
        var items=this.Items(array,new BoundScope(null),call.Location);
        if(items.Length is 0 or>SeriesLimit){throw this.Unsupported(call.Location,$"unnest は、1個から{SeriesLimit}個までの値を ARRAY[…] と書いた物だけを変換できます。");}
        var values=this.Common(items,call.Location,out var type);
        return([..values.Select(value=>new PgValue(value,type))],type);
    }
    private (PgValue[] Values,PgType Type) Series(Pg.FuncCall call){
        var none=new BoundScope(null);
        PgValue[] arguments=call.Args.SelectMany(PgSyntax.Parts).Any(static part=>part is Pg.ColumnRef)?[]:[..call.Args.Select(argument=>this.Value(argument,none))];
        if(arguments.Length is not(2 or 3)||!arguments.All(static argument=>(argument.Type.IsInteger||argument.Type.IsUnknown)&&long.TryParse(argument.Literal,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out _))
            ||arguments.All(static argument=>argument.Type.IsUnknown)){
            throw this.Unsupported(call.Location,"generate_series は、始まりと終わりと幅が整数の定数の物だけを変換できます。");
        }
        var type=arguments.Any(static argument=>argument.Type.Name=="int8")?PgType.Int8:PgType.Int4;
        var numbers=arguments.Select(static argument=>(Int128)long.Parse(argument.Literal!,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture)).ToArray();
        var step=numbers.Length==3?numbers[2]:1;
        if(step==0){throw this.Unsupported(call.Location,"generate_series の幅が 0 です。元の DB でもエラーになります。");}
        var values=new List<PgValue>();
        for(var number=numbers[0];step>0?number<=numbers[1]:number>=numbers[1];number+=step){
            if(values.Count==SeriesLimit){throw this.Unsupported(call.Location,$"generate_series の行が、{SeriesLimit}行を超えます。");}
            values.Add(Whole((long)number,type));
        }
        return([..values],type);
    }
}
