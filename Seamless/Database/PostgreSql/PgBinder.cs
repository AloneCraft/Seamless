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
    // いま読んでいる、一番外側の問い合わせ。
    private Pg.SelectStmt? whole;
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
    internal BoundQuery Query(Pg.SelectStmt select,IReadOnlyList<PgType> columns){
        var query=this.Bind(select,null,outermost:true);
        var actual=this.types[query];
        if(actual.Length!=columns.Count){throw this.Unsupported(-1,"結果の列の数が、目録の列の数と違います。");}
        for(var index=0;index<actual.Length;index++){
            // 目録では、長さの無い varchar と text は同じ型になる。
            if(actual[index].Name!=columns[index].Name&&!(actual[index].Name is "text" or "varchar"&&columns[index].Name is "text" or "varchar")){
                throw this.Unsupported(-1,$"{index+1}番目の列の型を、元の DB と同じに決められません。元は {columns[index]}、読み取った式は {actual[index]} です。");
            }
        }
        return query;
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
        var from=this.Sources([new(){RangeVar=table}],scope,out _);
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
        var whole=this.whole;
        this.whole??=select;
        try{
            this.AddCtes(select.WithClause);
            return this.Body(select,outer,outermost);
        }finally{(this.ctes,this.whole)=(visible,whole);}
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
        if(select.IntoClause is not null){throw this.Unsupported(-1,"SELECT INTO は、変換できません。");}
        if(select.ValuesLists.Count>0){return this.Ordered(select,this.Values(select,outer),outer,outermost);}
        if(select.Op is Pg.SetOperation.SetopNone or Pg.SetOperation.Undefined){return this.Select(select,outer,outermost);}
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
        return this.Ordered(select,this.Remember(new BoundSetQuery(this.Retype(left,common),this.Retype(right,common),operation,select.All),common),outer,outermost);
    }
    // UNION などの結果への ORDER BY と LIMIT。並べるキーは、結果の列の番号か名前だけ。
    private BoundQuery Ordered(Pg.SelectStmt select,BoundQuery query,BoundScope? outer,bool outermost){
        if(this.Limit(select,outermost,outer) is not{} count){return query;}
        var rows=this.Wrap(query);
        List<PgType> types=[..this.types[rows]];
        rows.Top=Top(count,select.SortClause.Select(node=>this.SortKey(node.SortBy,this.OutputColumn(node.SortBy.Node,rows,types,names:true)
            ??throw this.Unsupported(node.SortBy.Location,"UNION などの結果を、結果の列に無い値で並べる形は、変換できません。"))));
        return rows;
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

    private BoundQuery Select(Pg.SelectStmt query,BoundScope? outer,bool outermost){
        // DISTINCT だけなら、空の要素が1つ入る。
        if(query.DistinctClause.Any(static item=>item is{NodeCase:not Pg.Node.NodeOneofCase.None})){throw this.Unsupported(-1,"DISTINCT ON は、残る行を同じに決められないため、変換できません。");}
        var count=this.Limit(query,outermost,outer);
        if(query.GroupClause.Any(static node=>node.GroupingSet is not null)){return this.Sets(query,outer,count);}
        var (before,nested)=(this.aggregates,this.grouping);
        (this.aggregates,this.grouping)=(0,false);
        try{
            Pg.Node[] keys=[..query.GroupClause.SelectMany(Keys)];
            var group=this.Group(query,outer,keys,null);
            var (select,types)=(group.Select,group.Types);
            if(count is null){
                var settled=this.Settle(select);
                this.types[settled]=[..types];
                return settled;
            }
            var sorts=select.Distinct||select.HasAggregates||select.GroupBy.Count>0||select.SelectItems.Any(static item=>HasWindows(item.Expression))?null
                :this.WithWindows(query,select.Scope,()=>query.SortClause.Select(node=>this.SortKey(node.SortBy,this.OutputColumn(node.SortBy.Node,select,types,names:true)??this.Value(node.SortBy.Node,select.Scope))).ToArray());
            // OVER は LIMIT より前に計算するので、OVER のある問い合わせは、派生表に包んでから並べる。
            if(sorts is null||sorts.Any(static key=>HasWindows(key.Value.Expression))){
                var visible=types.Count;
                var positions=this.WithWindows(query,select.Scope,()=>this.Positions(query,group));
                return this.Sorted(query,this.Settle(select),types,visible,positions,count);
            }
            select.Top=Top(count,sorts);
            if(this.aggregates>0){throw this.Unsupported(-1,"ORDER BY の中だけの集約は、変換できません。");}
            this.types[select]=[..types];
            return select;
        }finally{(this.aggregates,this.grouping)=(before,nested);}
    }
    // (a,b) と書いた GROUP BY は、a,b と同じ。
    private static IEnumerable<Pg.Node> Keys(Pg.Node node)=>node.RowExpr is{} row?row.Args.SelectMany(Keys):[node];
    /// <summary>1つの SELECT。並べ替えと LIMIT は、まだ付いていない。</summary>
    /// <param name="Finish">結果の列に足す式を、GROUP BY の組に合わせて直す。</param>
    private sealed record Grouped(BoundSelect Select,List<PgType> Types,Func<BoundExpression,BoundExpression> Finish,int[] Same);
    /// <param name="active">GROUPING SETS の1つの組で使うキーの番号。GROUPING SETS が無ければ null。</param>
    private Grouped Group(Pg.SelectStmt query,BoundScope? outer,Pg.Node[] keys,int[]? active){
        var scope=new BoundScope(outer);
        var from=this.Sources(query.FromClause,scope,out var condition);
        BoundTree.AssignPaths(from,[],false);
        var select=new BoundSelect(scope,from){Distinct=query.DistinctClause.Count>0};
        if(query.WhereClause is{} where){condition=And(condition,this.Condition(where,scope));}
        if(condition is not null){select.Where=BoundTree.PushDownJoinConditions(condition,from,scope);}
        if(this.aggregates>0){throw this.Unsupported(-1,"WHERE か結合の条件の中の集約は、変換できません。");}
        var types=new List<PgType>();
        this.WithWindows(query,scope,()=>{
        foreach(var node in query.TargetList){
            var target=node.ResTarget;
            if(target.Val is{ColumnRef:{} reference}&&reference.Fields[^1].AStar is not null){
                foreach(var column in this.Star(reference,scope)){Add(column.Name,column.Read(reference.Location));}
                continue;
            }
            Add(target.Name.Length>0?target.Name:this.NameOf(target.Val),this.Value(target.Val,scope));
        }
        return 0;
        });
        if(active is not null&&select.SelectItems.Any(static item=>HasWindows(item.Expression))){throw this.Unsupported(-1,"GROUPING SETS、ROLLUP、CUBE と OVER の組み合わせは、変換できません。");}
        if(select.SelectItems.Count==0){throw this.Unsupported(-1,"列の無い SELECT は、変換できません。");}
        var values=new List<BoundExpression>();
        foreach(var node in keys){
            var key=this.OutputColumn(node,select,types)??this.Value(node,scope);
            // GROUP BY の名前は、変数より先に、結果の列の名前として読まれる。
            if(node.ColumnRef is{Fields:[{String:{} named}]}&&this.Parameters.TryGetValue(named.Sval,out var variable)&&ReferenceEquals(key,variable)&&select.SelectItems.Any(item=>item.Name==named.Sval)){
                throw this.Unsupported(node.ColumnRef.Location,$"GROUP BY の {named.Sval} が、変数と結果の列の両方に当たります。");
            }
            if(key.Type.Name=="bytea"){throw this.Unsupported(-1,"バイト列での GROUP BY は、変換できません。");}
            values.Add(this.Known(key).Expression);
        }
        if(select.Distinct&&types.Any(static type=>type.Name=="bytea")){throw this.Unsupported(-1,"バイト列の重複を除く DISTINCT は、変換できません。");}
        if(query.HavingClause is{} having){select.Having=this.Condition(having,scope);}
        select.GroupBy.AddRange(active is null?values:active.Select(index=>values[index]).Distinct());
        // HAVING だけか、空の組なら、表の行が無くても1つの組になる。
        select.HasAggregates=this.aggregates>0||select.GroupBy.Count==0&&(active is not null||select.Having is not null);
        BoundExpression Finish(BoundExpression expression)=>active is null?expression:this.Regrouped(expression,values,select.GroupBy);
        if(active is not null){
            for(var index=0;index<select.SelectItems.Count;index++){select.SelectItems[index]=select.SelectItems[index] with{Expression=Finish(select.SelectItems[index].Expression)};}
            if(select.Having is{} test){select.Having=Finish(test);}
        }
        return new(select,types,Finish,[..values.Select(value=>values.IndexOf(value))]);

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
    private BoundExpression? Limit(Pg.SelectStmt query,bool outermost,BoundScope? outer){
        // 行の数の式からは、この問い合わせの列は読めない。
        var scope=new BoundScope(outer);
        // 0 行目からの OFFSET は、指定が無いのと同じ。
        if(query.LimitOffset is{} offset&&offset.AConst is not{Isnull:true}&&this.Value(offset,scope).Literal!="0"){throw this.Unsupported(-1,"OFFSET は、変換できません。");}
        if(query.LimitCount is not{} limit||limit.AConst is{Isnull:true}){
            if(outermost&&this.KeepsOrder&&query.SortClause.Count>0){return Rows(long.MaxValue);}
            if(outermost){this.ExplainOrder(query);}
            return null;
        }
        if(query.LimitOption==Pg.LimitOption.WithTies){throw this.Unsupported(-1,"同じ順の行を全部返す FETCH FIRST は、変換できません。");}
        if(query.SortClause.Count==0){throw this.Unsupported(-1,"ORDER BY の無い LIMIT は、残る行が決まらないため、変換できません。");}
        var count=this.Value(limit,scope);
        if(long.TryParse(count.Literal,NumberStyles.None,CultureInfo.InvariantCulture,out var number)){return Rows(number);}
        return Call("LimitCount",PgType.Int8,this.Cast(count,PgType.Int8,-1).Expression);

        static BoundLiteral Rows(long number)=>new(string.Create(CultureInfo.InvariantCulture,$"(long?){number}L"),SqlTypeRules.BigInt);
    }
    private (PgValue Value,bool IsDescending,bool NullsFirst) SortKey(Pg.SortBy sort,PgValue key){
        if(sort.UseOp.Count>0){throw this.Unsupported(sort.Location,"ORDER BY … USING は、変換できません。");}
        // 偽、真の順に並ぶ。
        if(key.Type.Name=="bool"){key=new(new BoundConvert(key.Expression,SqlTypeRules.Int,0),PgType.Int4);}
        if(key.Type.IsText){
            // 言語ごとの順は作れないので、文字の番号の順にする。断らずに知らせる。
            if(!key.ByteOrder&&!this.Warnings.Any(static item=>item.Code=="PGT_TEXT_ORDER")){
                this.Warnings.Add(new(TranslationSeverity.Warning,"PGT_TEXT_ORDER","文字の並び順は、文字の番号の順になります。元の DB が言語ごとの順なら並びが違い、LIMIT などで選ぶ行が変わることがあります。",1,1));
            }
        }else if(!IsOrdered(key.Type)){throw this.Unsupported(sort.Location,$"{key.Type} の順は、元の DB の設定で変わるか、同じ順にできないため、変換できません。");}
        var descending=sort.SortbyDir==Pg.SortByDir.SortbyDesc;
        return(key,descending,sort.SortbyNulls==Pg.SortByNulls.First||sort.SortbyNulls!=Pg.SortByNulls.Last&&descending);
    }
    private static BoundTop Top(BoundExpression count,IEnumerable<(PgValue Value,bool IsDescending,bool NullsFirst)> keys)=>new(count,false,Order(keys));
    private static List<(BoundExpression,bool)> Order(IEnumerable<(PgValue Value,bool IsDescending,bool NullsFirst)> keys){
        var order=new List<(BoundExpression,bool)>();
        foreach(var (key,descending,nullsFirst) in keys){
            // PostgreSQL は、何も書かなければ NULL を一番大きい値として並べる。
            order.Add((new BoundCase([(new BoundIsNull(key.Expression,false),Integer(nullsFirst?0:1))],Integer(nullsFirst?1:0),SqlTypeRules.Int),false));
            order.Add((key.Expression,descending));
        }
        return order;
    }
    // 並べるキーの、結果の列での位置。結果に無いキーは、後ろに列を足す。
    private int[] Positions(Pg.SelectStmt query,Grouped group){
        var (select,types)=(group.Select,group.Types);
        var visible=types.Count;
        var positions=new List<int>();
        foreach(var node in query.SortClause){
            var sort=node.SortBy.Node;
            var position=this.OutputColumn(sort,select,types,names:true) is{} known?Enumerable.Range(0,types.Count).First(index=>ReferenceEquals(select.SelectItems[index].Expression,known.Expression))
                :query.TargetList.Count==visible?query.TargetList.ToList().FindIndex(item=>SameColumn(item.ResTarget.Val,sort)):-1;
            if(position<0){
                if(select.Distinct){throw this.Unsupported(node.SortBy.Location,"DISTINCT の結果を、結果の列に無い値で並べる形は、変換できません。");}
                position=select.SelectItems.Count;
                var key=this.Known(this.Value(sort,select.Scope));
                select.SelectItems.Add(new("",group.Finish(key.Expression)));
                types.Add(key.Type);
            }
            positions.Add(position);
        }
        select.HasAggregates|=this.aggregates>0;
        return [..positions];

        static bool SameColumn(Pg.Node left,Pg.Node right)=>left.ColumnRef is{} a&&right.ColumnRef is{} b&&a.Fields.Count==b.Fields.Count
            &&a.Fields.Zip(b.Fields).All(static pair=>pair.First.String is{} x&&pair.Second.String is{} y&&x.Sval==y.Sval);
    }
    // 組や重複をまとめた後の行を並べる。まとめた行を派生表に包み、外側で並べる。
    private BoundSelect Sorted(Pg.SelectStmt query,BoundQuery rows,List<PgType> types,int visible,int[] positions,BoundExpression count){
        this.types[rows]=[..types];
        var outer=this.Wrap(rows);
        outer.Top=Top(count,query.SortClause.Select((node,index)=>this.SortKey(node.SortBy,new(outer.SelectItems[positions[index]].Expression,types[positions[index]]))));
        // 並べるためだけの列は、結果に入れない。
        outer.SelectItems.RemoveRange(visible,outer.SelectItems.Count-visible);
        this.types[outer]=[..types.Take(visible)];
        return outer;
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
        return new BoundTableFrom(new(scope,alias,relation));
    }
    private BoundDerivedFrom Derived(BoundQuery query,string alias,string[] names,BoundScope scope){
        var types=this.types[query].ToList();
        SqlTypeDescriptor[] descriptors=[..types.Select(static type=>type.Descriptor)];
        var relation=new CatalogRelation("",alias,"",CSharpEmitter.TupleType(descriptors),
            [..types.Select((type,index)=>new CatalogColumn(index<names.Length?names[index]:query.Items[index].Name,$"Item{index+1}",type.Descriptor,true))]){InternalValues=true};
        var row=new RowBinding(scope,alias,relation);
        this.derived[row]=types;
        return new(row,query,descriptors);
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
    private IReadOnlyList<Visible> Star(Pg.ColumnRef reference,BoundScope scope){
        var visible=this.names[scope];
        if(reference.Fields.Count==1){return visible.Columns;}
        var alias=reference.Fields[^2].String.Sval;
        var ranges=visible.Ranges.Where(range=>range.Alias==alias).ToArray();
        return ranges is [var only]?only.Columns:throw this.Unsupported(reference.Location,$"{alias}.* の表が、1つに決まりません。");
    }
    private PgValue Resolve(Pg.ColumnRef reference,BoundScope? scope){
        if(reference.Fields.Any(static field=>field.String is null)){throw this.Unsupported(reference.Location,"行の全体を値として使う式は、変換できません。");}
        string[] names=[..reference.Fields.Select(static field=>field.String.Sval)];
        if(names.Length>3){throw this.Unsupported(reference.Location,"別の DB の列は、変換できません。");}
        var known=this.Parameters.TryGetValue(names.Length==2&&names[0]==this.FunctionName?names[1]:string.Join('\0',names),out var variable);
        if(known&&this.Conflict==PgConflict.Variable){return variable!;}
        for(var current=scope;current is not null;current=current.Outer){
            for(var visible=this.names.GetValueOrDefault(current);visible is not null;visible=visible.Outer){
                var columns=(names.Length==1?visible.Columns:visible.Ranges.Where(range=>range.Alias==names[^2]&&(names.Length<3||range.Schema==names[0])).SelectMany(static range=>range.Columns))
                    .Where(column=>column.Name==names[^1]).Take(2).ToArray();
                if(columns.Length>0&&known&&this.Conflict==PgConflict.Error){throw this.Unsupported(reference.Location,$"{string.Join(".",names)} が、変数と列の両方に当たります。元の DB でもエラーになります。");}
                if(columns.Length==1){return columns[0].Read(reference.Location);}
                if(columns.Length>1){throw this.Unsupported(reference.Location,$"列 {names[^1]} が、どの表の列か決まりません。");}
            }
        }
        if(known){return variable!;}
        if(this.Unreadable.TryGetValue(names[0],out var reason)){throw this.Unsupported(reference.Location,reason);}
        throw this.Unsupported(reference.Location,$"列 {string.Join(".",names)} が見つかりません。");
    }
}
