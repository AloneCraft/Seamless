namespace Seamless.Database.Oracle;

/// <summary>訳した問い合わせと、結果の列。</summary>
internal sealed record OracleOutput(string Sql,IReadOnlyList<(string Name,OracleValue Value)> Columns);

internal sealed partial class OracleReader{
    /// <summary>ビューを訳す。結果の列は、目録にある型へそろえる。</summary>
    /// <param name="columns">結果の列。目録に桁の無い数の型は、ここで決めた型に変える。</param>
    internal string View(string definition,(string Name,OracleColumnType Type)[] columns){
        var query=OracleSyntaxTree.View(definition);
        if(query.Ordered){this.Notes["VIEW_ORDER"]="元の DB では、並べ替えた順に行が出ます。取り込んだ後は、行は同じですが、順は決まりません。順が要るときは、読むときに並べ替えてください。";}
        var output=this.Query(query,(index,value)=>{
            if(index>=columns.Length){throw Refuse("結果の列の数が、目録と違います。");}
            var (made,type)=Matched(value,columns[index].Type,columns[index].Name);
            columns[index].Type=type;
            return made;
        },[..columns.Select(static column=>column.Name)]);
        return output.Columns.Count==columns.Length?output.Sql:throw Refuse("結果の列の数が、目録と違います。");
    }
    /// <summary>ビューの列の値を、目録の型にする。目録の型と、訳した値の種類が違えば、読み違いがあるので断る。</summary>
    private static (OracleValue Value,OracleColumnType Type) Matched(OracleValue value,OracleColumnType type,string column){
        value=value.Ratio is null?AsValue(value):throw Refuse($"列 {column} が、割り算か平均の結果を、桁を決めずに返します。元の DB は約40桁の値を返し、C# の桁に入りません。ROUND、TRUNC、CAST のどれかで桁を決めてください。");
        // 計算で作った列の長さは、0 になることがある。
        if(type is{Characters:0,Name:"CHAR" or "NCHAR" or "VARCHAR2" or "NVARCHAR2"}){type=type with{Bytes=1,Characters=1};}
        if(type.Name=="NUMBER"&&type.Precision is null){
            if(value.Kind==OracleKind.Null){type=type with{Precision=9,Scale=0};}
            // 計算の結果には、桁の決まりが無い。式から数えた桁にする。
            else if(value.IsUnsized){type=type with{Scale=value.Scale==0?0:null};}
            else if(value.Kind==OracleKind.Number){type=type with{Precision=value.Scale==0?Math.Max(value.Precision,9):value.Precision,Scale=value.Scale};}
        }
        var shape=Shape(type);
        if(value.Kind==OracleKind.Null){return (shape with{Sql=$"CAST(NULL AS {shape.TypeText})"},type);}
        if(value.Kind==shape.Kind&&shape.Padded&&!value.Padded&&(value.IsChar!=true||value.Length!=type.Characters)){throw Refuse($"列 {column} の型は {type} ですが、後ろに空白を埋めた値かどうかが、式から決まりません。CAST(… AS VARCHAR2({Text(type.Characters)} CHAR)) で決めてください。");}
        if(value.Kind!=shape.Kind){throw Refuse($"列 {column} の型 {type} が、式から求めた種類と違います。");}
        if(value.Padded&&!shape.Padded){throw Refuse($"列 {column} は、CHAR の値を {type} として返します。RTRIM で後ろの空白を消してください。");}
        return (value.Kind is OracleKind.Text&&!shape.Padded||value.TypeText==shape.TypeText&&value.Constant is null?value:shape with{Sql=$"CAST({value.Sql} AS {shape.TypeText})"},type);
    }

    // ---- 問い合わせ ----
    /// <param name="shape">結果の列ごとに、値を直す。</param>
    private OracleOutput Query(OracleQuery query,Func<int,OracleValue,OracleValue>? shape,string[]? names=null){
        if(query.Tables.Length!=0){
            var outer=this.scope;
            this.scope=new(outer);
            try{
                foreach(var table in query.Tables){
                    if(!this.scope.Tables.TryAdd(table.Name,this.Derived(table.Query,table.Columns))){throw Refuse($"WITH の名前 {table.Name} が重なっています。");}
                }
                return this.Query(query with{Tables=[]},shape,names);
            }finally{this.scope=outer;}
        }
        return query is OracleSelect select?this.Select(select,shape,names):this.Set((OracleSetQuery)query,shape,names);
    }
    private OracleOutput Derived(OracleQuery query,string[] names){
        var output=this.Query(query,null,names.Length==0?null:names);
        return names.Length==0||names.Length==output.Columns.Count?output:throw Refuse("列の名前の数が、問い合わせの列の数と違います。");
    }
    // 結果の列に置ける値。
    private static OracleValue Shown(OracleValue value)=>Whole(AsValue(value)) is var shown&&shown.Kind==OracleKind.Null?shown with{Sql="CAST(NULL AS nvarchar(1))"}:shown;
    private OracleOutput Set(OracleSetQuery set,Func<int,OracleValue,OracleValue>? shape,string[]? names){
        var (left,right)=(this.Query(set.Left,null),this.Query(set.Right,null));
        if(left.Columns.Count!=right.Columns.Count){throw Refuse($"{set.Operator} の、列の数が違います。");}
        var types=left.Columns.Zip(right.Columns,(first,second)=>{
            OracleValue[] pair=[first.Value,second.Value];
            if(!set.All&&pair.Any(static value=>value.Kind==OracleKind.Bytes)){throw Refuse("バイト列の、同じ値をまとめる形は、まだ変換できません。");}
            var type=pair.All(value=>value.Kind==pair[0].Kind&&value.TypeText==pair[0].TypeText&&value.Kind is OracleKind.Bytes or OracleKind.Double or OracleKind.Zoned)?pair[0]:Unified(pair);
            // 名前を付けた列として読むので、中の式は残さない。
            return type with{Sql="",NotNull=pair.All(static value=>value.NotNull),Open=null,Word=null,Constant=null};
        }).ToArray();
        OracleValue Same(int index,OracleValue value){
            var type=types[index];
            value=Shown(value);
            var result=type.Kind==OracleKind.Null?value:value.Kind==OracleKind.Null?type with{Sql=$"CAST(NULL AS {type.TypeText})"}
                :type with{Sql=type.Kind==OracleKind.Text||value.TypeText==type.TypeText?value.Sql:$"CAST({value.Sql} AS {type.TypeText})"};
            return shape is null?result:shape(index,result);
        }
        (left,right)=(this.Query(set.Left,Same,names),this.Query(set.Right,Same,names));
        // Oracle は、どれも左から順に働く。SQL Server は INTERSECT が強いので、囲んで順を決める。
        return new($"{Grouped(set.Left,left.Sql)} {set.Operator}{(set.All?" ALL":"")} {Grouped(set.Right,right.Sql)}",left.Columns);

        static string Grouped(OracleQuery part,string sql)=>part is OracleSetQuery?"("+sql+")":sql;
    }
    /// <param name="into">値を入れる変数。書いていれば、列の名前の代わりに使う。</param>
    /// <param name="mark">行があれば 1 を入れる変数。</param>
    private OracleOutput Select(OracleSelect select,Func<int,OracleValue,OracleValue>? shape,string[]? names,Func<int,string>? into=null,string? mark=null){
        var outer=this.scope;
        var scope=this.scope=new(outer);
        try{
            var (from,where)=this.From(select);
            var keys=select.GroupBy.Select(key=>this.Key(key,select)).ToArray();
            if(keys.Length!=0){scope.Keys=[..keys];}
            var items=new List<(string Name,OracleValue Value)>();
            foreach(var item in select.Items){
                if(item.Expression is not null){
                    Add(item.Name??(item.Expression as OracleName)?.Parts[^1]??FormattableString.Invariant($"COLUMN {items.Count}"),this.Translate(item.Expression));
                    continue;
                }
                if(scope.Merged.Count!=0){throw Refuse("USING と一緒の * は、列の並びが変わるため、変換できません。列を書いてください。");}
                var rows=scope.Rows.Where(row=>item.Qualifier is null||row.Alias==item.Qualifier).ToArray();
                if(rows.Length==0){throw Refuse($"{item.Qualifier}.* の表が見つかりません。");}
                foreach(var (name,value) in rows.SelectMany(static row=>row.Columns)){
                    if(scope.Keys is not null){scope.Uses.Add((name,value.Sql));}
                    Add(name,value);
                }
            }
            var having=select.Having is null?"":" HAVING "+this.Condition(select.Having);
            var (sorted,places)=("",Array.Empty<(OracleOrder Order,int Place)>());
            if(select.Order is{} order&&ReferenceEquals(order,this.sorting)){
                var values=order.Value.Select(item=>(item,Value:Listed(item.Value,items)??this.Translate(item.Value))).ToArray();
                // まとめた行は、結果の列だけで並べられる。どれも結果の列なら、問い合わせを囲んで並べる。
                if(keys.Length!=0&&items.Select(static item=>item.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()==items.Count){
                    places=[..values.Select(value=>(value.item,items.FindIndex(item=>item.Value.Sql==Shown(value.Value).Sql)))];
                    if(places.Any(static place=>place.Place<0)){places=[];}
                }
                if(places.Length==0){sorted=Sorting(values.Select(value=>this.Sorted(value.item,value.Value)).ToArray());}
            }
            if(scope.Uses.FirstOrDefault(use=>scope.Keys?.Contains(use.Sql)==false) is{Column:{} column}){throw Refuse($"GROUP BY の式と、選ぶ式の列 {column} を、同じ形に直せませんでした。");}
            if(select.Distinct&&items.Any(static item=>item.Value.Kind==OracleKind.Bytes)){throw Refuse("バイト列の DISTINCT は、まだ変換できません。");}
            var output=new OracleOutput($"SELECT {(select.Distinct?"DISTINCT ":"")}{string.Join(",",items.Select((item,index)=>into is null?$"{item.Value.Sql} AS {Quote(item.Name)}":$"{into(index)}={item.Value.Sql}"))}{(mark is null?"":$",{mark}=1")}{from}{where}{(keys.Length==0?"":" GROUP BY "+string.Join(",",keys))}{having}{sorted}",items);
            return places.Length==0?output:this.Arranged(output,places.Select(place=>(place.Order,(OracleExpression)new OracleLiteral(OracleLiteralKind.Number,Text(place.Place+1)))));

            void Add(string name,OracleValue value)=>items.Add((names is null?name:items.Count<names.Length?names[items.Count]:throw Refuse("列の名前の数が、問い合わせの列の数と違います。"),shape is null?Shown(value):shape(items.Count,value)));
        }finally{this.scope=outer;}
    }
    // GROUP BY の1つ。
    private string Key(OracleExpression key,OracleSelect select){
        if(key is OracleName{Parts:[var name]}&&this.scope!.Rows.All(row=>row.Columns.All(column=>column.Name!=name))&&!this.scope.Merged.ContainsKey(name)&&select.Items.FirstOrDefault(item=>item.Name==name)?.Expression is{} aliased){key=aliased;}
        var value=Whole(this.Value(key));
        if(value.Kind is OracleKind.Bytes or OracleKind.Double or OracleKind.Zoned){throw Refuse("浮動小数、バイト列、時間帯のある日時での GROUP BY は、まだ変換できません。");}
        return value.Kind!=OracleKind.Null&&value.Constant is null&&value.Word is null?value.Sql:throw Refuse("GROUP BY に、決まった値を書いています。");
    }

    // ---- FROM ----
    /// <summary>FROM と WHERE を訳す。(+) の付いた条件は、左外部結合の条件にする。</summary>
    private (string From,string Where) From(OracleSelect select){
        var scope=this.scope!;
        var sources=new List<(string Sql,Row[] Rows)>();
        foreach(var source in select.From){
            // 1行だけの表。ほかの表と並べても、行は変わらない。
            if(source is OracleTableSource{Schema:null or "SYS",Name:"DUAL"}&&context.Relation("DUAL") is null){continue;}
            var before=scope.Rows.Count;
            var sql=this.Source(source);
            sources.Add((source is OracleJoin&&select.From.Length>1?"("+sql+")":sql,[..scope.Rows.Skip(before)]));
        }
        var conditions=new List<OracleExpression>();
        if(select.Where is not null){Split(select.Where);}
        var placed=new HashSet<int>();
        var optional=conditions.Where(static condition=>Names(condition).Any(static name=>name.Optional)).Select(condition=>{
            var names=Names(condition).Select(name=>(name.Optional,Place:this.Place(name,sources))).ToArray();
            var owners=names.Where(static name=>name.Optional).Select(static name=>name.Place).Distinct().ToArray();
            return owners is [>=0 and var owner]?(Owner:owner,Needs:names.Select(static name=>name.Place).Where(place=>place>=0&&place!=owner).ToHashSet(),Condition:condition):throw Refuse("(+) の付いた列が、1つの表の物ではありません。");
        }).ToLookup(static item=>item.Owner);
        var from=new global::System.Text.StringBuilder();
        for(var index=0;index<sources.Count;index++){
            if(optional.Contains(index)){continue;}
            from.Append(from.Length==0?" FROM ":" CROSS JOIN ").Append(sources[index].Sql);
            placed.Add(index);
        }
        while(placed.Count<sources.Count){
            var next=Enumerable.Range(0,sources.Count).FirstOrDefault(index=>!placed.Contains(index)&&optional[index].All(item=>item.Needs.IsSubsetOf(placed)),-1);
            if(next<0||from.Length==0){throw Refuse("(+) の外部結合の順を決められません。");}
            this.joining=true;
            try{from.Append($" LEFT JOIN {sources[next].Sql} ON {string.Join(" AND ",optional[next].Select(item=>this.Condition(item.Condition)))}");}finally{this.joining=false;}
            Loosen(sources[next].Rows);
            placed.Add(next);
        }
        var rest=conditions.Where(static condition=>!Names(condition).Any(static name=>name.Optional)).Select(this.Condition).ToArray();
        return (from.ToString(),rest.Length==0?"":" WHERE "+string.Join(" AND ",rest));

        void Split(OracleExpression condition){
            if(condition is OracleBinary{Operator:"AND"} both){
                Split(both.Left);
                Split(both.Right);
            }else{conditions.Add(condition);}
        }
    }
    // 列を持つ表の番号。外側の問い合わせの列なら -1。
    private int Place(OracleName name,List<(string Sql,Row[] Rows)> sources)=>sources.FindIndex(source=>source.Rows.Any(row=>(name.Parts.Length==1||row.Alias==name.Parts[^2])&&row.Columns.Any(column=>column.Name==name.Parts[^1])));
    /// <summary>式の中の名前。中の問い合わせは含めない。</summary>
    private static IEnumerable<OracleName> Names(OracleExpression? expression)=>expression switch{
        OracleName name=>[name],
        OracleNot not=>Names(not.Operand),
        OracleMinus minus=>Names(minus.Operand),
        OracleBinary binary=>Names(binary.Left).Concat(Names(binary.Right)),
        OracleIsNull test=>Names(test.Operand),
        OracleBetween between=>Names(between.Operand).Concat(Names(between.Low)).Concat(Names(between.High)),
        OracleInList list=>Names(list.Operand).Concat(list.Items.SelectMany(Names)),
        OracleInQuery query=>Names(query.Operand),
        OracleLike like=>Names(like.Operand).Concat(Names(like.Pattern)),
        OracleCase choice=>Names(choice.Input).Concat(choice.Branches.SelectMany(static branch=>Names(branch.When).Concat(Names(branch.Then)))).Concat(Names(choice.Else)),
        OracleCast cast=>Names(cast.Operand),
        OracleCall call=>call.Arguments.Concat(call.Over?.Partition??[]).Concat(call.Over?.Order.Select(static key=>key.Value)??[]).SelectMany(Names),
        _=>[]
    };
    // 外部結合で、相手の行が無いことのある表の列。
    private static void Loosen(IEnumerable<Row> rows){
        foreach(var row in rows){
            for(var index=0;index<row.Columns.Count;index++){row.Columns[index]=(row.Columns[index].Name,row.Columns[index].Value with{NotNull=false});}
        }
    }
    private string Source(OracleSource source){
        var scope=this.scope!;
        switch(source){
            case OracleTableSource table:{
                if(table.Schema is not null&&table.Schema!=context.Owner){throw Refuse($"別の利用者の表 {table.Schema}.{table.Name} を読みます。");}
                if(table.Schema is null){
                    for(var at=scope;at is not null;at=at.Outer){
                        if(at.Tables.TryGetValue(table.Name,out var common)){return Placed(common,table.Alias);}
                    }
                }
                var relation=context.Relation(table.Name)??throw Refuse($"表かビュー {table.Name} を取り込まないため、これを読むビューも取り込みません。");
                var alias=table.Alias;
                if(this.removing is{} removed){
                    // 行を消す表には、別名を付けない。
                    if(scope.Outer is null){alias=removed;}
                    else if(alias==removed){throw Refuse($"別名を付けた表 {removed} から行を消す文の中で、同じ表を別名なしで読んでいます。");}
                }
                var row=new Row(table.Alias,relation);
                foreach(var column in relation.Columns){
                    var value=Shape(column.Type) with{Sql=Quote(alias)+"."+Quote(column.Name),NotNull=!column.Nullable};
                    // 印のある列は、元の DB の NULL を、空の値で持っている。
                    row.Columns.Add((column.Name,!column.Marked?value:value.Kind switch{
                        OracleKind.Text when !value.Padded=>value with{Sql=$"NULLIF({value.Sql},N'')",NotNull=false,Open=value.Sql},
                        OracleKind.Bytes=>value with{Sql=$"CASE WHEN DATALENGTH({value.Sql})<>0 THEN {value.Sql} END",NotNull=false},
                        _=>value with{Sql=$"CASE WHEN {value.Sql}<>N'' THEN {value.Sql} END",NotNull=false}
                    }));
                }
                Add(row);
                return $"[dbo].{Quote(relation.Name)} AS {Quote(table.Alias)}";
            }
            case OracleDerivedSource derived:{
                // 同じ FROM のほかの表は、中からは見えない。
                this.scope=scope.Outer;
                OracleOutput output;
                try{output=this.Derived(derived.Query,[]);}finally{this.scope=scope;}
                return Placed(output,derived.Alias);
            }
            case OracleJoin join:{
                var start=scope.Rows.Count;
                var left=this.Source(join.Left);
                var middle=scope.Rows.Count;
                var right=this.Source(join.Right);
                if(join.Right is OracleJoin){right="("+right+")";}
                if(join.Kind=="CROSS"){return left+" CROSS JOIN "+right;}
                var conditions=new List<string>();
                if(join.On is not null){conditions.Add(this.Condition(join.On));}
                foreach(var name in join.Using){
                    if(join.Kind=="FULL"){throw Refuse("USING と一緒の FULL JOIN は、まだ変換できません。結ぶ列を ON に書いてください。");}
                    var (first,second)=(One(name,start,middle),One(name,middle,scope.Rows.Count));
                    conditions.Add(this.Compare("=",first,second).Sql);
                    scope.Merged[name]=join.Kind=="RIGHT"?second:first;
                }
                if(join.Kind is "LEFT" or "FULL"){Loosen(scope.Rows.Skip(middle));}
                if(join.Kind is "RIGHT" or "FULL"){Loosen(scope.Rows.Skip(start).Take(middle-start));}
                return $"{left} {join.Kind} JOIN {right} ON {string.Join(" AND ",conditions)}";
            }
        }
        throw Refuse("FROM のこの形は読めません。");

        OracleValue One(string name,int from,int to)=>scope.Merged.TryGetValue(name,out var merged)&&from==0?merged
            :scope.Rows.Skip(from).Take(to-from).SelectMany(static row=>row.Columns).Where(column=>column.Name==name).ToArray() is [var only]?only.Value:throw Refuse($"USING の列 {name} が、1つに決まりません。");
        void Add(Row row){
            // SQL Server は、別名の大文字と小文字を区別しない。
            if(scope.Rows.Any(other=>other.Alias.Equals(row.Alias,StringComparison.OrdinalIgnoreCase))){throw Refuse($"同じ名前の表 {row.Alias} が、FROM に2つあります。");}
            scope.Rows.Add(row);
        }
        string Placed(OracleOutput output,string alias){
            var row=new Row(alias,null);
            foreach(var (name,value) in output.Columns){
                if(row.Columns.Any(column=>column.Name.Equals(name,StringComparison.OrdinalIgnoreCase))){throw Refuse($"{alias} の列の名前 {name} が重なっています。");}
                row.Columns.Add((name,value with{Sql=Quote(alias)+"."+Quote(name),Word=null,Constant=null,Open=null}));
            }
            Add(row);
            return "("+output.Sql+") AS "+Quote(alias);
        }
    }
}
