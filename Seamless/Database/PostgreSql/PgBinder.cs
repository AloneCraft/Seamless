using System.Collections.Immutable;
using System.Globalization;
using Seamless.Database.SqlTranslation;
using Pg=PgSqlParser;

namespace Seamless.Database.PostgreSql;

/// <summary>値と、その PostgreSQL の型。</summary>
/// <param name="Literal">定数の、元の文字。定数でなければ null。</param>
/// <param name="ByteOrder">COLLATE "C" と書いた文字か。</param>
/// <param name="Clock">今の日時を読んだ値なら、その日時を持つ変数の名前。</param>
internal sealed record PgValue(BoundExpression Expression,PgType Type,string? Literal=null,bool ByteOrder=false,string? Clock=null);
/// <summary>名前が列と変数の両方に当たるときに、どちらを使うか。</summary>
internal enum PgConflict{Column,Variable,Error}

/// <summary>PostgreSQL の構文を、型の決まった中間表現へ直す。答えが変わる形は、理由を付けて断る。</summary>
internal sealed partial class PgBinder(TranslationCatalog catalog,PgSyntax syntax){
    // 入れ子が深いと、読む側の呼び出しも深くなる。本物の定義では数十段で足りる。
    private const int DepthLimit=400;
    // WITH の名前は、使うたびに中身を訳し直す。何重にも使うと、訳す量が倍々に増える。
    private const int QueryLimit=500;
    private sealed record Cte(Pg.Node Query,string[] Columns,ImmutableDictionary<string,Cte> Visible);
    private ImmutableDictionary<string,Cte> ctes=ImmutableDictionary<string,Cte>.Empty;
    private readonly Dictionary<BoundQuery,PgType[]> types=new(ReferenceEqualityComparer.Instance);
    private int depth,queries;
    // いま読んでいる SELECT の中で見つけた集約の数。
    private int aggregates;
    /// <summary>関数の引数と変数。名前は小文字にせず、そのまま比べる。. でつないだ名前は、間を \0 にする。</summary>
    internal IReadOnlyDictionary<string,PgValue> Parameters{get;init;}=ImmutableDictionary<string,PgValue>.Empty;
    /// <summary>ここでは読めない変数の名前と、その理由。</summary>
    internal IReadOnlyDictionary<string,string> Unreadable{get;init;}=ImmutableDictionary<string,string>.Empty;
    /// <summary>名前が列と引数の両方に当たるときの決まり。</summary>
    internal PgConflict Conflict{get;init;}
    /// <summary>今の日時を持つ C# の変数。無ければ、今の日時を読む式は断る。</summary>
    internal string? Clock{get;init;}
    /// <summary>長さの決まった文字へ入れるときに、はみ出しを実行時に確かめるか。確かめないなら、はみ出しうる形を断る。</summary>
    internal bool ChecksLength{get;init;}
    /// <summary>一番外側の ORDER BY を、LIMIT が無くても守るか。</summary>
    internal bool KeepsOrder{get;init;}
    /// <summary>引数の前に付くことがある、関数の名前。</summary>
    internal string? FunctionName{get;init;}
    /// <summary>スキーマの付いていない表と関数を探す、スキーマの順。ビューの定義には必ずスキーマが付くので、空にする。</summary>
    internal IReadOnlyList<string> SearchPath{get;init;}=[];
    /// <summary>訳したが、元と同じにならない所。</summary>
    internal List<TranslationDiagnostic> Warnings{get;}=[];

    private TranslationUnsupportedException Unsupported(int location,string message,string code="PGT010")=>syntax.Unsupported(location,code,message);
    private T Nested<T>(Func<T> bind,int location=-1){
        if(++this.depth>DepthLimit){throw this.Unsupported(location,"式か問い合わせの入れ子が深すぎます。");}
        try{return bind();}finally{this.depth--;}
    }

    // ---- 問い合わせ ----
    /// <summary>一番外側の問い合わせを読み、結果の列をその型にする。</summary>
    /// <param name="keepDuplicates">SQL で読むときに、同じ値の行を元と同じ数だけ返すか。</param>
    internal BoundQuery Query(Pg.SelectStmt select,IReadOnlyList<PgType> columns,bool keepDuplicates){
        var query=this.Bind(select,null,outermost:true);
        var actual=this.types[query];
        if(actual.Length!=columns.Count){throw this.Unsupported(-1,"結果の列の数が、目録の列の数と違います。");}
        for(var index=0;index<actual.Length;index++){
            // 目録では、長さの無い varchar と text は同じ型になる。
            if(actual[index].Name!=columns[index].Name&&!(actual[index].Name is "text" or "varchar"&&columns[index].Name is "text" or "varchar")){
                throw this.Unsupported(-1,$"{index+1}番目の列の型を、元の DB と同じに決められません。元は {columns[index]}、読み取った式は {actual[index]} です。");
            }
        }
        // C# を書く部品は、一番外側の UNION ALL と GROUP BY の同じ値の行を1つにまとめる。派生表の行は、1つずつ別の行のまま残る。
        return keepDuplicates&&(query is BoundSetQuery{All:true}||query is BoundSelect{Distinct:false} grouped&&HiddenKeys(grouped).Any())?this.Wrap(query):query;
    }
    /// <summary>行を返す関数の中身。結果の列を、宣言した型へ直す。</summary>
    internal BoundSelect Rows(Pg.SelectStmt select,IReadOnlyList<PgType> columns){
        var query=this.Bind(select,null,outermost:true);
        var actual=this.types[query];
        if(actual.Length!=columns.Count){throw this.Unsupported(-1,"結果の列の数が、関数の列の数と違います。");}
        var plain=query is BoundSelect{GroupBy.Count:0,Having:null,Distinct:false,Top:null} simple?simple:this.Wrap(query);
        for(var index=0;index<columns.Count;index++){
            var item=plain.SelectItems[index];
            plain.SelectItems[index]=item with{Expression=this.Cast(new(item.Expression,actual[index]),columns[index],-1).Expression};
        }
        return plain;
    }
    /// <summary>変数へ入れるか、順に読む問い合わせ。列の型は <see cref="Types"/> で分かる。</summary>
    internal BoundSelect Source(Pg.SelectStmt select){
        var query=this.Bind(select,null,outermost:true);
        return query is BoundSelect{GroupBy.Count:0,Having:null,Distinct:false} simple&&!(simple.HasAggregates&&simple.Top is not null)?simple:this.Wrap(query);
    }
    /// <summary>1つの表の、条件に合う行と、その行から求める値。UPDATE と DELETE に使う。</summary>
    internal BoundSelect Target(Pg.RangeVar table,Pg.Node? where,IEnumerable<(Pg.Node Value,PgType Type)> values){
        var scope=new BoundScope(null);
        var from=this.Table(table,scope);
        BoundTree.AssignPaths(from,[],false);
        var select=new BoundSelect(scope,from);
        if(where is not null){select.Where=this.Condition(where,scope);}
        foreach(var (value,type) in values){select.SelectItems.Add(new("",this.Cast(this.Value(value,scope),type,-1).Expression));}
        if(this.aggregates>0){throw this.Unsupported(-1,"UPDATE と DELETE の中の集約は、変換できません。");}
        return select;
    }
    /// <summary>条件を1つ書いた、FROM の無い SELECT。</summary>
    internal BoundExpression Test(Pg.SelectStmt select)=>this.Plain(this.Condition(Only(select)??Subquery(select),new BoundScope(null)));
    /// <summary>値を1つ書いた SELECT。型は変えない。</summary>
    internal PgValue Single(Pg.SelectStmt select)=>this.Plain(this.Known(this.Value(Only(select)??Subquery(select),new BoundScope(null))));
    private T Plain<T>(T value)=>this.aggregates==0?value:throw this.Unsupported(-1,"FROM の無い集約は、変換できません。");
    private static Pg.Node Subquery(Pg.SelectStmt? select)=>new(){SubLink=new(){SubLinkType=Pg.SubLinkType.ExprSublink,Subselect=new(){SelectStmt=select}}};
    private static Pg.Node? Only(Pg.SelectStmt? select)=>select is{FromClause.Count:0,WhereClause:null,Op:Pg.SetOperation.SetopNone,TargetList:[{ResTarget.Val:{} only}],GroupClause.Count:0,HavingClause:null,WithClause:null,
        LimitCount:null,LimitOffset:null,DistinctClause.Count:0,ValuesLists.Count:0,IntoClause:null}&&only.ColumnRef?.Fields[^1].AStar is null?only:null;
    /// <summary>1つの値を返す関数の中身。</summary>
    internal BoundExpression Routine(Pg.SelectStmt? select,Pg.Node? value,PgType target){
        var node=value??Only(select)??Subquery(select);
        return this.Plain(this.Cast(this.Value(node,new BoundScope(null)),target,-1).Expression);
    }
    private static IEnumerable<BoundExpression> HiddenKeys(BoundSelect select)=>select.GroupBy.Where(key=>!select.SelectItems.Any(item=>item.Expression==key));
    // 問い合わせの全部の列を、派生表から読む形にする。
    private BoundSelect Wrap(BoundQuery query){
        var scope=new BoundScope(null);
        var from=this.Derived(query,"",[],scope);
        BoundTree.AssignPaths(from,[],false);
        var outer=new BoundSelect(scope,from);
        outer.SelectItems.AddRange(from.Row.Relation.Columns.Select(column=>new BoundSelectItem(column.Name,new BoundColumn(from.Row,column))));
        this.types[outer]=this.types[query];
        return outer;
    }
    internal IReadOnlyList<PgType> Types(BoundQuery query)=>this.types[query];
    private BoundQuery Bind(Pg.SelectStmt select,BoundScope? outer,bool outermost=false)=>this.Nested(()=>{
        if(++this.queries>QueryLimit){throw this.Unsupported(-1,"問い合わせの数が多すぎます。");}
        var visible=this.ctes;
        try{
            this.AddCtes(select.WithClause);
            return this.Body(select,outer,outermost);
        }finally{this.ctes=visible;}
    });
    private void AddCtes(Pg.WithClause? clause){
        foreach(var node in clause?.Ctes??[]){
            var cte=node.CommonTableExpr;
            if(cte.SearchClause is not null||cte.CycleClause is not null){throw this.Unsupported(cte.Location,"再帰の順や輪を調べる WITH は、変換できません。");}
            // 自分より前に書いた名前だけが見える。RECURSIVE と書いて自分を使うと、見つからない名前として断る。
            this.ctes=this.ctes.SetItem(cte.Ctename,new(cte.Ctequery,[..cte.Aliascolnames.Select(static name=>name.String.Sval)],this.ctes.Remove(cte.Ctename)));
        }
    }
    private BoundQuery Body(Pg.SelectStmt select,BoundScope? outer,bool outermost){
        if(select.LockingClause.Count>0){throw this.Unsupported(-1,"FOR UPDATE などの行のロックは、変換できません。");}
        if(select.ValuesLists.Count>0){throw this.Unsupported(-1,"VALUES の行の並びは、変換できません。");}
        if(select.IntoClause is not null){throw this.Unsupported(-1,"SELECT INTO は、変換できません。");}
        if(select.Op is Pg.SetOperation.SetopNone or Pg.SetOperation.Undefined){return this.Select(select,outer,outermost);}
        if(select.LimitCount is not null||select.LimitOffset is not null){throw this.Unsupported(-1,"UNION などの結果への LIMIT と OFFSET は、変換できません。");}
        if(outermost&&this.KeepsOrder&&select.SortClause.Count>0){throw this.Unsupported(-1,"UNION などの結果を並べ替えて順に使う形は、変換できません。");}
        if(outermost){this.ExplainOrder(select);}
        var operation=select.Op switch{
            Pg.SetOperation.SetopUnion=>SetOperation.Union,
            Pg.SetOperation.SetopIntersect=>SetOperation.Intersect,
            _=>SetOperation.Except
        };
        if(select.All&&operation!=SetOperation.Union){throw this.Unsupported(-1,"INTERSECT ALL と EXCEPT ALL は、行の数を同じにできないため、変換できません。");}
        var left=this.Bind(select.Larg,outer);
        var right=this.Bind(select.Rarg,outer);
        var (a,b)=(this.types[left],this.types[right]);
        if(a.Length!=b.Length){throw this.Unsupported(-1,"UNION などの左右で、列の数が違います。");}
        PgType[] common=[..a.Zip(b,(x,y)=>this.Common(x,y,-1))];
        if(!select.All&&common.Any(static type=>type.Name=="bytea")){throw this.Unsupported(-1,"バイト列を比べて重複を除く UNION などは、変換できません。");}
        return this.Remember(new BoundSetQuery(this.Retype(left,common),this.Retype(right,common),operation,select.All),common);
    }
    private BoundQuery Remember(BoundQuery query,PgType[] columns){
        this.types[query]=columns;
        return query;
    }
    private BoundQuery Retype(BoundQuery query,PgType[] columns){
        if(query is BoundSetQuery set){return this.Remember(new BoundSetQuery(this.Retype(set.Left,columns),this.Retype(set.Right,columns),set.Operation,set.All),columns);}
        var select=(BoundSelect)query;
        var current=this.types[query];
        for(var index=0;index<columns.Length;index++){
            select.SelectItems[index]=select.SelectItems[index] with{Expression=this.Cast(new(select.SelectItems[index].Expression,current[index]),columns[index],-1).Expression};
        }
        return this.Remember(select,columns);
    }
    private void ExplainOrder(Pg.SelectStmt select){
        if(select.SortClause.Count==0){return;}
        this.Warnings.Add(new(TranslationSeverity.Warning,"PGT_ORDER","定義の中の ORDER BY は外しました。行の順が要るときは、読む側で並べ替えてください。",1,1));
    }

    private BoundSelect Select(Pg.SelectStmt query,BoundScope? outer,bool outermost){
        if(query.WindowClause.Count>0){throw this.Unsupported(-1,"窓関数は、変換できません。");}
        var before=this.aggregates;
        this.aggregates=0;
        var scope=new BoundScope(outer);
        var conditions=new List<Action>();
        BoundFrom? from=null;
        foreach(var item in query.FromClause){
            var next=this.From(item,scope,conditions);
            from=from is null?next:new BoundJoinFrom(from,next,JoinKind.Cross);
        }
        from??=new BoundUnitFrom();
        BoundTree.AssignPaths(from,[],false);
        // 結合の条件は、FROM の表が全部見えるようになってから読む。
        foreach(var condition in conditions){condition();}
        var select=new BoundSelect(scope,from){Distinct=query.DistinctClause.Count>0};
        // DISTINCT だけなら、空の要素が1つ入る。
        if(query.DistinctClause.Any(static item=>item is{NodeCase:not Pg.Node.NodeOneofCase.None})){throw this.Unsupported(-1,"DISTINCT ON は、残る行を同じに決められないため、変換できません。");}
        if(query.WhereClause is{} where){select.Where=BoundTree.PushDownJoinConditions(this.Condition(where,scope),from,scope);}
        if(this.aggregates>0){throw this.Unsupported(-1,"WHERE か結合の条件の中の集約は、変換できません。");}
        var types=new List<PgType>();
        foreach(var node in query.TargetList){
            var target=node.ResTarget;
            if(target.Val is{ColumnRef:{} reference}&&reference.Fields[^1].AStar is not null){
                foreach(var row in this.StarRows(reference,scope)){
                    foreach(var column in row.Relation.Columns){Add(column.Name,this.Column(row,column,reference.Location));}
                }
                continue;
            }
            Add(target.Name.Length>0?target.Name:this.NameOf(target.Val),this.Value(target.Val,scope));
        }
        if(select.SelectItems.Count==0){throw this.Unsupported(-1,"列の無い SELECT は、変換できません。");}
        foreach(var node in query.GroupClause){
            if(node.GroupingSet is not null){throw this.Unsupported(-1,"GROUPING SETS、ROLLUP、CUBE は、変換できません。");}
            var key=this.OutputColumn(node,select,types)??this.Value(node,scope);
            // GROUP BY の名前は、変数より先に、結果の列の名前として読まれる。
            if(node.ColumnRef is{Fields:[{String:{} named}]}&&this.Parameters.TryGetValue(named.Sval,out var variable)&&ReferenceEquals(key,variable)&&select.SelectItems.Any(item=>item.Name==named.Sval)){
                throw this.Unsupported(node.ColumnRef.Location,$"GROUP BY の {named.Sval} が、変数と結果の列の両方に当たります。");
            }
            if(key.Type.Name=="bytea"){throw this.Unsupported(-1,"バイト列での GROUP BY は、変換できません。");}
            select.GroupBy.Add(this.Known(key).Expression);
        }
        if(select.Distinct&&types.Any(static type=>type.Name=="bytea")){throw this.Unsupported(-1,"バイト列の重複を除く DISTINCT は、変換できません。");}
        if(query.HavingClause is{} having){select.Having=this.Condition(having,scope);}
        select.HasAggregates=this.aggregates>0;
        if(select.Having is not null&&!select.HasAggregates&&select.GroupBy.Count==0){throw this.Unsupported(-1,"集約も GROUP BY も無い HAVING は、変換できません。");}
        if(this.Limit(query,outermost,scope) is{} count){
            if(select.Distinct||select.HasAggregates||select.GroupBy.Count>0){
                var sorted=this.Sorted(query,select,types,scope,count);
                this.aggregates=before;
                return sorted;
            }
            select.Top=Top(count,query.SortClause.Select(node=>this.SortKey(node.SortBy,this.OutputColumn(node.SortBy.Node,select,types,names:true)??this.Value(node.SortBy.Node,scope))));
        }
        this.aggregates=before;
        this.types[select]=[..types];
        return select;

        void Add(string name,PgValue value){
            value=this.Known(value);
            select.SelectItems.Add(new(name,value.Expression));
            types.Add(value.Type);
        }
    }
    // GROUP BY と ORDER BY の、番号と結果の列の名前。
    private PgValue? OutputColumn(Pg.Node node,BoundSelect select,List<PgType> types,bool names=false){
        if(node.AConst is{ValCase:Pg.A_Const.ValOneofCase.Ival} constant){
            var number=constant.Ival.Ival;
            return number>=1&&number<=types.Count?new(select.SelectItems[number-1].Expression,types[number-1]):throw this.Unsupported(constant.Location,"結果の列に無い番号です。");
        }
        if(names&&node.ColumnRef is{Fields:[{String:{} name}]}){
            var found=Enumerable.Range(0,types.Count).Where(index=>select.SelectItems[index].Name==name.Sval).ToArray();
            if(found.Length>0){return new(select.SelectItems[found[0]].Expression,types[found[0]]);}
        }
        return null;
    }
    // 残す行の数。並べ替えだけを守るときは、一番大きい数。何も要らなければ null。
    private long? Limit(Pg.SelectStmt query,bool outermost,BoundScope scope){
        // 0 行目からの OFFSET は、指定が無いのと同じ。
        if(query.LimitOffset is{} offset&&this.Value(offset,scope).Literal!="0"){throw this.Unsupported(-1,"OFFSET は、変換できません。");}
        if(query.LimitCount is not{} limit||limit.AConst is{Isnull:true}){
            if(outermost&&this.KeepsOrder&&query.SortClause.Count>0){return long.MaxValue;}
            if(outermost){this.ExplainOrder(query);}
            return null;
        }
        if(query.LimitOption==Pg.LimitOption.WithTies){throw this.Unsupported(-1,"同じ順の行を全部返す FETCH FIRST は、変換できません。");}
        if(query.SortClause.Count==0){throw this.Unsupported(-1,"ORDER BY の無い LIMIT は、残る行が決まらないため、変換できません。");}
        return long.TryParse(this.Value(limit,scope).Literal,NumberStyles.None,CultureInfo.InvariantCulture,out var count)?count:throw this.Unsupported(-1,"定数でない LIMIT は、変換できません。");
    }
    private (PgValue Value,bool IsDescending,bool NullsFirst) SortKey(Pg.SortBy sort,PgValue key){
        if(sort.UseOp.Count>0){throw this.Unsupported(sort.Location,"ORDER BY … USING は、変換できません。");}
        // 偽、真の順に並ぶ。
        if(key.Type.Name=="bool"){key=new(new BoundConvert(key.Expression,SqlTypeRules.Int,0),PgType.Int4);}
        if(!IsOrdered(key.Type)){throw this.Unsupported(sort.Location,$"{key.Type} の順は、元の DB の設定で変わるか、同じ順にできないため、変換できません。");}
        var descending=sort.SortbyDir==Pg.SortByDir.SortbyDesc;
        return(key,descending,sort.SortbyNulls==Pg.SortByNulls.First||sort.SortbyNulls!=Pg.SortByNulls.Last&&descending);
    }
    private static BoundTop Top(long count,IEnumerable<(PgValue Value,bool IsDescending,bool NullsFirst)> keys){
        var order=new List<(BoundExpression,bool)>();
        foreach(var (key,descending,nullsFirst) in keys){
            // PostgreSQL は、何も書かなければ NULL を一番大きい値として並べる。
            order.Add((new BoundCase([(new BoundIsNull(key.Expression,false),Integer(nullsFirst?0:1))],Integer(nullsFirst?1:0),SqlTypeRules.Int),false));
            order.Add((key.Expression,descending));
        }
        return new(new BoundLiteral(string.Create(CultureInfo.InvariantCulture,$"(long?){count}L"),SqlTypeRules.BigInt),false,order);
    }
    // 組や重複をまとめた後の行を並べる。まとめた行を派生表に包み、外側で並べる。
    private BoundSelect Sorted(Pg.SelectStmt query,BoundSelect select,List<PgType> types,BoundScope scope,long count){
        var visible=types.Count;
        var positions=new List<int>();
        foreach(var node in query.SortClause){
            var sort=node.SortBy.Node;
            var position=this.OutputColumn(sort,select,types,names:true) is{} known?Enumerable.Range(0,types.Count).First(index=>ReferenceEquals(select.SelectItems[index].Expression,known.Expression))
                :query.TargetList.Count==visible?query.TargetList.ToList().FindIndex(item=>SameColumn(item.ResTarget.Val,sort)):-1;
            if(position<0){
                if(select.Distinct){throw this.Unsupported(node.SortBy.Location,"DISTINCT の結果を、結果の列に無い値で並べる形は、変換できません。");}
                position=select.SelectItems.Count;
                var key=this.Known(this.Value(sort,scope));
                select.SelectItems.Add(new("",key.Expression));
                types.Add(key.Type);
            }
            positions.Add(position);
        }
        select.HasAggregates=this.aggregates>0;
        this.types[select]=[..types];
        var outer=this.Wrap(select);
        outer.Top=Top(count,query.SortClause.Select((node,index)=>this.SortKey(node.SortBy,new(outer.SelectItems[positions[index]].Expression,types[positions[index]]))));
        // 並べるためだけの列は、結果に入れない。
        outer.SelectItems.RemoveRange(visible,outer.SelectItems.Count-visible);
        this.types[outer]=[..types.Take(visible)];
        return outer;

        static bool SameColumn(Pg.Node left,Pg.Node right)=>left.ColumnRef is{} a&&right.ColumnRef is{} b&&a.Fields.Count==b.Fields.Count
            &&a.Fields.Zip(b.Fields).All(static pair=>pair.First.String is{} x&&pair.Second.String is{} y&&x.Sval==y.Sval);
    }
    private static BoundLiteral Integer(int value)=>new(string.Create(CultureInfo.InvariantCulture,$"(int?){value}"),SqlTypeRules.Int);
    // 大きさの順が、設定によらず同じになる型。
    private static bool IsOrdered(PgType type)=>type.IsNumber||type.Name is "date" or "time" or "timestamp" or "timestamptz";
    // 名前の無い列に、PostgreSQL が付ける名前。
    private string NameOf(Pg.Node node)=>node.NodeCase switch{
        Pg.Node.NodeOneofCase.ColumnRef=>node.ColumnRef.Fields[^1].String.Sval,
        Pg.Node.NodeOneofCase.FuncCall=>node.FuncCall.Funcname[^1].String.Sval,
        Pg.Node.NodeOneofCase.TypeCast=>this.NameOf(node.TypeCast.Arg) is var name and not "?column?"?name:node.TypeCast.TypeName.Names[^1].String.Sval,
        Pg.Node.NodeOneofCase.CoalesceExpr=>"coalesce",
        Pg.Node.NodeOneofCase.CaseExpr=>node.CaseExpr.Defresult is{} other&&this.NameOf(other) is var name and not "?column?"?name:"case",
        Pg.Node.NodeOneofCase.CollateClause=>this.NameOf(node.CollateClause.Arg),
        _=>"?column?"
    };

    // ---- FROM ----
    private BoundFrom From(Pg.Node node,BoundScope scope,List<Action> conditions)=>this.Nested(()=>{
        switch(node.NodeCase){
            case Pg.Node.NodeOneofCase.RangeVar:return this.Table(node.RangeVar,scope);
            case Pg.Node.NodeOneofCase.RangeSubselect:{
                var derived=node.RangeSubselect;
                if(derived.Lateral){throw this.Unsupported(-1,"LATERAL は、変換できません。");}
                return this.Derived(this.Bind(derived.Subquery.SelectStmt,scope.Outer),derived.Alias?.Aliasname??"",Names(derived.Alias),scope);
            }
            case Pg.Node.NodeOneofCase.JoinExpr:{
                var join=node.JoinExpr;
                if(join.Alias is not null||join.JoinUsingAlias is not null){throw this.Unsupported(-1,"結合の全体に付けた名前は、変換できません。");}
                if(join.IsNatural){throw this.Unsupported(-1,"NATURAL の結合は、変換できません。");}
                var left=this.From(join.Larg,scope,conditions);
                var right=this.From(join.Rarg,scope,conditions);
                var bound=join.Jointype switch{
                    Pg.JoinType.JoinInner=>new BoundJoinFrom(left,right,join.Quals is null&&join.UsingClause.Count==0?JoinKind.Cross:JoinKind.Inner),
                    Pg.JoinType.JoinLeft=>new BoundJoinFrom(left,right,JoinKind.Left),
                    // 右外部結合は、左右を入れ替えた左外部結合と同じ。
                    Pg.JoinType.JoinRight=>new BoundJoinFrom(right,left,JoinKind.Left),
                    _=>throw this.Unsupported(-1,"FULL JOIN は、変換できません。")
                };
                if(join.Quals is{} condition){conditions.Add(()=>bound.Condition=this.Condition(condition,scope));}
                else if(join.UsingClause.Count>0){
                    conditions.Add(()=>bound.Condition=join.UsingClause.Select(name=>this.Compare("=",Shared(left,name.String.Sval),Shared(right,name.String.Sval),-1))
                        .Aggregate(static (x,y)=>new BoundLogical('&',x,y)));
                }
                return bound;

                PgValue Shared(BoundFrom side,string name){
                    // 前の USING でまとめた列は、一番左の表の列を使う。
                    var rows=scope.Rows.Where(BoundTree.RowsUnder(side).Contains).Where(row=>row.Relation.Columns.Any(column=>column.Name==name)).ToArray();
                    if(rows.Length!=1){throw this.Unsupported(-1,$"USING の列 {name} が、どの表の列か決まりません。");}
                    return this.Column(rows[0],rows[0].Relation.Columns.Single(column=>column.Name==name),-1);
                }
            }
            case Pg.Node.NodeOneofCase.RangeFunction:throw this.Unsupported(-1,"FROM の中の関数は、変換できません。");
            default:throw this.Unsupported(-1,"FROM の中のこの形は、変換できません。");
        }
    });
    private static string[] Names(Pg.Alias? alias)=>[..(alias?.Colnames??[]).Select(static name=>name.String.Sval)];
    private BoundFrom Table(Pg.RangeVar table,BoundScope scope){
        var alias=table.Alias?.Aliasname??table.Relname;
        if(table.Schemaname.Length==0&&this.ctes.TryGetValue(table.Relname,out var cte)){
            var visible=this.ctes;
            this.ctes=cte.Visible;
            try{
                if(cte.Query.SelectStmt is not{} query){throw this.Unsupported(table.Location,"行を変える WITH は、変換できません。");}
                return this.Derived(this.Bind(query,null),alias,[..Names(table.Alias).Concat(cte.Columns.Skip(table.Alias?.Colnames.Count??0))],scope);
            }finally{this.ctes=visible;}
        }
        if(!table.Inh){throw this.Unsupported(table.Location,"FROM の ONLY は、変換できません。");}
        var schema=table.Schemaname.Length>0?table.Schemaname:this.SearchPath.FirstOrDefault(name=>catalog.Find(name,table.Relname) is{} found&&found.Schema==name&&found.Name==table.Relname)??"";
        // 目録は大文字と小文字を区別しない。PostgreSQL は区別するので、見つけた名前も比べる。
        if(catalog.Find(schema,table.Relname) is not{} relation||relation.Schema!=schema||relation.Name!=table.Relname){
            throw this.Unsupported(table.Location,$"使っている表かビュー {schema}.{table.Relname} が、取り込む物の中にありません。","PGT_RELATION");
        }
        var names=Names(table.Alias);
        if(names.Length>0){relation=relation with{Columns=[..relation.Columns.Select((column,index)=>index<names.Length?column with{Name=names[index]}:column)]};}
        var row=new RowBinding(scope,alias,relation);
        scope.Rows.Add(row);
        return new BoundTableFrom(row);
    }
    private BoundDerivedFrom Derived(BoundQuery query,string alias,string[] names,BoundScope scope){
        var types=this.types[query].ToList();
        // GROUP BY の組は、選んだ列が同じでも別々の行になる。組の鍵も持たせて、1つにまとまらないようにする。
        if(query is BoundSelect{Distinct:false} grouped){
            foreach(var key in HiddenKeys(grouped).ToArray()){grouped.SelectItems.Add(new("",key));}
        }
        SqlTypeDescriptor[] descriptors=[..query.Items.Select((item,index)=>index<types.Count?types[index].Descriptor:item.Expression.Type)];
        var identity=!BoundTree.IsSetLike(query);
        var relation=new CatalogRelation("",alias,"",CSharpEmitter.TupleType(descriptors,identity),
            // 隠した列は、名前では選べない。
            [..types.Select((type,index)=>new CatalogColumn(index<names.Length?names[index]:query.Items[index].Name,$"Item{index+1}",type.Descriptor,true))]){InternalValues=true};
        var row=new RowBinding(scope,alias,relation);
        this.derived[row]=types;
        scope.Rows.Add(row);
        return new(row,query,descriptors,identity);
    }
    // 派生表の列は、目録の型に直すと消えてしまう桁の情報を、別に覚えておく。
    private readonly Dictionary<RowBinding,List<PgType>> derived=[];

    // ---- 列 ----
    private PgValue Column(RowBinding row,CatalogColumn column,int location){
        if(this.derived.TryGetValue(row,out var known)){
            var index=int.Parse(column.CSharpName.AsSpan(4),CultureInfo.InvariantCulture)-1;
            return new(new BoundColumn(row,column),known[index]);
        }
        var type=PgType.Of(column.Type)??throw this.Unsupported(location,$"列 {column.Name} の型は、式の中で使えません。");
        BoundExpression value=new BoundColumn(row,column);
        return new(column.Type.Name=="tinyint"?new BoundConvert(value,PgType.Int2.Descriptor,0):value,type);
    }
    private IEnumerable<RowBinding> StarRows(Pg.ColumnRef reference,BoundScope scope){
        if(reference.Fields.Count==1){return scope.Rows;}
        var alias=reference.Fields[^2].String.Sval;
        var rows=scope.Rows.Where(row=>row.Alias==alias).ToArray();
        return rows.Length==1?rows:throw this.Unsupported(reference.Location,$"{alias}.* の表が、1つに決まりません。");
    }
    private PgValue Resolve(Pg.ColumnRef reference,BoundScope? scope){
        if(reference.Fields.Any(static field=>field.String is null)){throw this.Unsupported(reference.Location,"行の全体を値として使う式は、変換できません。");}
        string[] names=[..reference.Fields.Select(static field=>field.String.Sval)];
        if(names.Length>3){throw this.Unsupported(reference.Location,"別の DB の列は、変換できません。");}
        var known=this.Parameters.TryGetValue(names.Length==2&&names[0]==this.FunctionName?names[1]:string.Join('\0',names),out var variable);
        if(known&&this.Conflict==PgConflict.Variable){return variable!;}
        for(var current=scope;current is not null;current=current.Outer){
            var rows=current.Rows.Where(row=>names.Length==1||row.Alias==names[^2]&&(names.Length<3||row.Relation.Schema==names[0]))
                .SelectMany(row=>row.Relation.Columns.Where(column=>column.Name==names[^1]).Select(column=>(Row:row,Column:column))).Take(2).ToArray();
            if(rows.Length>0&&known&&this.Conflict==PgConflict.Error){throw this.Unsupported(reference.Location,$"{string.Join(".",names)} が、変数と列の両方に当たります。元の DB でもエラーになります。");}
            if(rows.Length==1){return this.Column(rows[0].Row,rows[0].Column,reference.Location);}
            if(rows.Length>1){throw this.Unsupported(reference.Location,$"列 {names[^1]} が、どの表の列か決まりません。");}
        }
        if(known){return variable!;}
        if(this.Unreadable.TryGetValue(names[0],out var reason)){throw this.Unsupported(reference.Location,reason);}
        throw this.Unsupported(reference.Location,$"列 {string.Join(".",names)} が見つかりません。");
    }
}
