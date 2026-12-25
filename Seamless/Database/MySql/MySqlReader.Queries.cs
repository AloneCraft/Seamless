namespace Seamless.Database.MySql;

/// <summary>訳した問い合わせと、結果の列。</summary>
internal sealed record MySqlOutput(string Sql,IReadOnlyList<(string Name,MySqlValue Value)> Columns){
    /// <summary>結果を求めるのに、表を読む関数を呼び出すか。</summary>
    internal bool LooksUp{get;init;}
    /// <summary>Sql が、文の初めの WITH で付けた名前か。</summary>
    internal bool IsNamed{get;init;}
}

internal sealed partial class MySqlReader{
    /// <summary>ビューを訳す。結果の列は、目録にある型へそろえる。</summary>
    /// <param name="unstable">途中の桁を丸めて返す列。ほかのビューが計算に使うと、結果が変わりうる。</param>
    internal string View(string definition,(string Name,MySqlColumnType Type)[] columns,HashSet<string> unstable){
        this.viewing=true;
        var query=MySqlSyntax.Query(definition,default);
        if(query.Count is not null||query.Offset is not null){throw Refuse("ビューの LIMIT は、まだ変換できません。");}
        if(query.Order.Length!=0){
            this.Notes["VIEW_ORDER"]="元の DB では、並べ替えた順に行が出ます。取り込んだ後は、行は同じですが、順は決まりません。順が要るときは、読むときに並べ替えてください。";
            query=query with{Order=[]};
        }
        var output=this.Query(query,(index,value)=>{
            if(value.Shown is not null||value.OnlyShown){unstable.Add(columns[index].Name);}
            // ROUND(値,-2) などは、目録の型に入らない大きさの値を返すことがある。その分だけ、列の型を広げる。
            var type=columns[index].Type;
            if(type.Name=="decimal"&&value.Kind==MySqlKind.Decimal&&value.Precision-value.Scale-(type.Precision!.Value-type.Scale!.Value) is >0 and var more){
                columns[index].Type=type=type with{Precision=Math.Min(28,type.Precision.Value+more)};
            }
            return this.Matched(value,type);
        },names:[..columns.Select(static column=>column.Name)]);
        return output.Columns.Count==columns.Length?this.Headed(output.Sql):throw Refuse("結果の列の数が、目録と違います。");
    }
    // ビューの列の値を、目録の型にする。MySQL が決めた型なので、値は必ず入る。
    private MySqlValue Matched(MySqlValue value,MySqlColumnType type){
        value=Show(value);
        if(value.Kind==MySqlKind.Null){
            // 値の無い列の型は、長さ 0 のバイト列になっている。
            return new(type.Length==0?"CAST(NULL AS nvarchar(1))":"CAST(NULL AS "+Shape(type).TypeText+")",MySqlKind.Null,"");
        }
        if(value.Kind==MySqlKind.Text){return Labeled(value);}
        if(value.Kind==MySqlKind.Double&&type.Scale is not null&&!value.Sql.EndsWith(']')){throw Refuse("浮動小数を、決まった桁で返します(PI() など)。返す前に ROUND か CAST で桁を決めてください。");}
        if(value.Kind is MySqlKind.Bytes or MySqlKind.Timestamp or MySqlKind.Time){return value;}
        var shape=Shape(type);
        return shape.TypeText==value.TypeText&&value.Literal is null?value:shape with{Sql="CAST("+value.Sql+" AS "+shape.TypeText+")"};
    }
    private static MySqlValue Typed(MySqlValue value)=>value.Kind switch{
        MySqlKind.Null=>new("CAST(NULL AS int)",MySqlKind.Null,"int"),
        MySqlKind.Text=>Labeled(value),
        _=>value
    };

    // ---- 問い合わせ ----
    /// <param name="shape">結果の列ごとに、値を直す。</param>
    /// <param name="ordered">結果の並びが、読む側に見えるか。</param>
    private MySqlOutput Query(MySqlQuery query,Func<int,MySqlValue,MySqlValue>? shape,string[]? names=null,bool ordered=false){
        if(query.Into.Length!=0){throw Refuse("INTO は、手続きの文の外側の SELECT にだけ書けます。");}
        if(query.Tables.Length!=0){
            var combined=this.combined;
            this.combined=false;
            var outer=this.scope;
            this.scope=new(outer);
            try{
                foreach(var table in query.Tables){
                    if(table.IsRecursive&&Mentions(table.Query,table.Name)){
                        this.Recursive(table,this.scope);
                        continue;
                    }
                    if(!this.scope.Tables.TryAdd(table.Name,this.Derived(table.Query,table.Columns))){throw Refuse($"WITH の名前 {table.Name} が重なっています。");}
                }
                this.combined=combined;
                return this.Query(query with{Tables=[]},shape,names,ordered);
            }finally{this.scope=outer;}
        }
        return query switch{
            MySqlSelect select=>this.Select(select,shape,names,ordered),
            MySqlSetQuery set=>this.Set(set,shape,names,ordered),
            _=>throw Refuse("この問い合わせは読めません。")
        };
    }
    // FROM に置く問い合わせ。割り算の結果は、結果に出す桁へ丸める。
    private MySqlOutput Derived(MySqlQuery query,string[] names){
        var output=this.Query(query,static (_,value)=>Typed(Show(value) with{OnlyShown=value.Shown is not null}),names.Length==0?null:names);
        return names.Length==0||names.Length==output.Columns.Count?output:throw Refuse("列の名前の数が、問い合わせの列の数と違います。");
    }
    private MySqlOutput Set(MySqlSetQuery set,Func<int,MySqlValue,MySqlValue>? shape,string[]? names,bool ordered){
        if(set.Count is not null||set.Offset is not null){throw Refuse($"{set.Operator} の結果の LIMIT は、まだ変換できません。");}
        var (left,right)=(Side(set.Left,null,null),Side(set.Right,null,null));
        if(left.Columns.Count!=right.Columns.Count){throw Refuse($"{set.Operator} の、列の数が違います。");}
        var types=left.Columns.Zip(right.Columns,(first,second)=>(MySqlValue[])[first.Value,second.Value]).Select(pair=>{
            if(pair.Any(static value=>value.Shown is not null||value.OnlyShown)){throw Refuse($"{set.Operator} の列に、割り算の結果があります。先に ROUND か CAST で桁を決めてください。");}
            if(!set.All&&pair.Any(static value=>value.Kind==MySqlKind.Bytes)){throw Refuse("バイト列の同じ値をまとめる形は、SQL Server では後ろの 0 を区別しないため、変換できません。");}
            return pair[0].Kind==MySqlKind.Bytes&&pair[1].Kind==MySqlKind.Bytes?pair[0] with{Length=pair[0].Length is{} one&&pair[1].Length is{} other?Math.Max(one,other):null}:this.Unified(pair,out _);
        }).ToArray();
        MySqlValue Same(int index,MySqlValue value){
            var type=types[index];
            value=AsNumber(value);
            if(type.Kind is MySqlKind.Null or MySqlKind.Bytes){return Typed(value) with{Length=type.Length};}
            value=value.Kind==MySqlKind.Null?type with{Sql="CAST(NULL AS "+type.TypeText+")"}:type.Kind==MySqlKind.Text?Collated(this.AsText(value),Known(type.Collation)) with{Collation=type.Collation}
                :value.TypeText==type.TypeText?value:type with{Sql="CAST("+value.Sql+" AS "+type.TypeText+")"};
            // 列の長さは、長いほうに合わせる。
            return value with{Length=type.Length};
        }
        MySqlValue Shaped(int index,MySqlValue value)=>shape is null?Same(index,value):shape(index,Same(index,value));
        // 照合順序の違う列は、混ぜた後の照合順序で、同じ値をまとめる。
        (left,right)=(Side(set.Left with{Order=[]},Shaped,names),Side(set.Right with{Order=[]},Shaped,names));
        var sql=$"{Grouped(set.Left,left.Sql)} {set.Operator}{(set.All?" ALL":"")} {Grouped(set.Right,right.Sql)}";
        if(ordered&&set.Order.Length!=0){
            sql+=" ORDER BY "+string.Join(",",set.Order.Select(order=>{
                var at=order.Expression is MySqlLiteral{Kind:MySqlLiteralKind.Integer} ordinal&&int.TryParse(ordinal.Text,out var number)?number-1
                    :order.Expression is MySqlName{Parts:[var name]}?left.Columns.Select(static column=>column.Name).ToList().FindIndex(column=>column.Equals(name,StringComparison.OrdinalIgnoreCase)):-1;
                return at>=0&&at<left.Columns.Count?Text(at+1)+(order.Descending?" DESC":""):throw Refuse($"{set.Operator} の結果の並べ替えは、結果の列だけを変換できます。");
            }));
        }
        return new(sql,left.Columns);

        MySqlOutput Side(MySqlQuery part,Func<int,MySqlValue,MySqlValue>? shape,string[]? names){
            this.combined=true;
            return this.Query(part,shape,names);
        }
        static string Grouped(MySqlQuery part,string sql)=>part is MySqlSetQuery?"("+sql+")":sql;
    }
    // 作った C# は、取り出した行をまとめるときに DB を読めない。
    private static NotSupportedException Looked(string place)=>Refuse($"{place}で、表を読む関数を呼び出しています。関数の値を求めるビューを別に作り、それを読んでください。");
    private MySqlOutput Select(MySqlSelect select,Func<int,MySqlValue,MySqlValue>? shape,string[]? names,bool ordered,Func<MySqlValue[],string>? assign=null){
        var outer=this.scope;
        var scope=this.scope=new(outer);
        var combined=this.combined;
        this.combined=false;
        try{
            var from=select.From is null?"":" FROM "+this.Source(select.From);
            if(scope.Lookups!=0||scope.LooksUp&&scope.Rows.Count>1){throw Looked("結合");}
            var where="";
            if(select.Where is not null){
                where=" WHERE "+this.Condition(select.Where);
                this.Follow(select.Where,null);
            }
            // FROM の中の問い合わせは、外側と1つにまとめられる。
            scope.Lookups=scope.LooksUp?1:0;
            foreach(var item in select.Items){
                if(item is{Expression:{} expression,Name:{} alias}){scope.Aliases.TryAdd(alias,expression);}
            }
            var keys=select.GroupBy.Select(key=>this.Key(key,select)).ToList();
            if(keys.Count!=0){scope.Keys=[..keys];}
            var items=new List<(string Name,MySqlValue Value,string Raw)>();
            foreach(var item in select.Items){
                if(item.Expression is null){
                    if(scope.Merged.Count!=0){throw Refuse("USING と一緒の * は、列の並びが変わるため、変換できません。列を書いてください。");}
                    var rows=scope.Rows.Where(row=>item.Qualifier is null||row.Alias.Equals(item.Qualifier,StringComparison.OrdinalIgnoreCase)).ToArray();
                    if(rows.Length==0){throw Refuse($"{item.Qualifier}.* の表が見つかりません。");}
                    foreach(var row in rows){
                        foreach(var column in row.Columns){
                            if(scope.Keys is not null){scope.Uses.Add((row,column.Name,column.Value.Sql));}
                            Add(column.Name,column.Value);
                        }
                    }
                    continue;
                }
                Add(item.Name??(item.Text.Length>64?item.Text[..64]:item.Text),this.Translate(item.Expression));
            }
            var having="";
            scope.SeesAliases=true;
            if(select.Having is not null){having=" HAVING "+this.Condition(select.Having);}
            var order=select.Order.Length!=0&&(ordered||select.Count is not null)?" ORDER BY "+string.Join(",",select.Order.Select(item=>this.Order(item,assign is null?items:[])+(item.Descending?" DESC":""))):"";
            scope.SeesAliases=false;
            if(scope.Keys is not null){this.Depend(scope,keys);}
            if(scope.Lookups!=0&&(combined||select.Distinct||keys.Count!=0||scope.Aggregated)){throw Looked(combined?"UNION などでつないだ SELECT":select.Distinct?"DISTINCT の列":"集計のある SELECT");}
            if(select.Distinct){
                foreach(var (_,value,_) in items){
                    if(value.Shown is not null||value.OnlyShown){throw Refuse("DISTINCT の列に、割り算の結果があります。先に ROUND か CAST で桁を決めてください。");}
                    if(value.Kind==MySqlKind.Bytes){throw Refuse("バイト列の DISTINCT は、SQL Server では後ろの 0 を区別しないため、変換できません。");}
                }
            }
            var top="";
            if(select.Offset is not null and not MySqlLiteral{Kind:MySqlLiteralKind.Integer,Text:"0"}){throw Refuse("LIMIT で、始めの行を飛ばす形は、まだ変換できません。");}
            if(select.Count is not null){
                var count=this.Number(select.Count);
                top=count.Kind==MySqlKind.Integer?$"TOP ({count.Sql}) ":throw Refuse("LIMIT の行の数は、整数だけを変換できます。");
                if(select.Order.Length==0&&assign is null){this.Notes["LIMIT_ORDER"]="並べ替えの無い LIMIT があります。どの行が選ばれるかは、元の DB でも決まっていないので、違う行になることがあります。";}
            }
            var columns=items.Select(static item=>(item.Name,item.Value)).ToArray();
            // 上から何行かを取る問い合わせを囲んだだけの SELECT。共通の変換は、列の名前だけを書いた形を読む。
            var bare=ordered&&assign is null&&select.From is MySqlDerivedSource{Query.Count:not null,Alias:var wrapped}&&items.All(item=>item.Value.Sql==Quote(wrapped)+"."+Quote(item.Name));
            var list=assign is null?string.Join(",",items.Select(item=>bare?Quote(item.Name):$"{item.Value.Sql} AS {Quote(item.Name)}")):assign([..items.Select(static item=>item.Value)]);
            // 選ぶ列などに同じ RTRIM(列) が無ければ、まとめるキーも、後ろの空白を区別しない比べ方にする。
            keys=[..keys.Select(key=>scope.Padded.TryGetValue(key,out var padded)&&!(list+having+order).Contains(key,StringComparison.Ordinal)?padded:key)];
            return new($"SELECT {(select.Distinct?"DISTINCT ":"")}{top}{list}{from}{where}{(keys.Count==0?"":" GROUP BY "+string.Join(",",keys))}{having}{order}",columns){LooksUp=scope.Lookups!=0};

            void Add(string name,MySqlValue value){
                var shaped=shape is null?AsNumber(value):shape(items.Count,value);
                if(shape is null&&shaped.Kind==MySqlKind.Text&&select.Distinct){shaped=Labeled(shaped);}
                items.Add((names?.ElementAtOrDefault(items.Count)??name,shaped,AsNumber(value).Sql));
            }
        }finally{this.scope=outer;}
    }
    private string Order(MySqlOrder order,List<(string Name,MySqlValue Value,string Raw)> items){
        if(order.Expression is MySqlLiteral{Kind:MySqlLiteralKind.Integer} ordinal){return int.TryParse(ordinal.Text,out var number)&&number>=1&&number<=items.Count?ordinal.Text:throw Refuse("ORDER BY の列の番号が、結果の列にありません。");}
        var value=this.Number(order.Expression);
        if(value.Shown is not null||value.OnlyShown){throw Refuse("割り算の結果で並べ替えると、丸める前の桁で順が変わることがあります。先に ROUND か CAST で桁を決めてください。");}
        if(value.Kind==MySqlKind.Bytes){throw Refuse("バイト列での並べ替えは、変換できません。");}
        // 結果の列と同じ式なら、番号で書く。
        var at=items.FindIndex(item=>item.Raw==value.Sql);
        return at>=0&&(value.Kind!=MySqlKind.Text||items[at].Value.Label==Known(value.Collation))?Text(at+1):Labeled(value).Sql is var key&&key.EndsWith(" COLLATE "+Labeled(value).Label,StringComparison.Ordinal)?"("+key+")":key;
    }
    // GROUP BY の1つ。列の名前を、選ぶ列の別名より先に見る。
    private string Key(MySqlExpression key,MySqlSelect select){
        var scope=this.scope!;
        if(key is MySqlLiteral{Kind:MySqlLiteralKind.Integer} ordinal){
            key=int.TryParse(ordinal.Text,out var number)&&number>=1&&number<=select.Items.Length&&select.Items[number-1].Expression is{} item?item:throw Refuse("GROUP BY の列の番号が、選ぶ列にありません。");
        }else if(key is MySqlName{Parts:[var name]}&&!scope.Rows.Any(row=>row.Columns.Any(column=>column.Name.Equals(name,StringComparison.OrdinalIgnoreCase)))&&scope.Aliases.TryGetValue(name,out var aliased)){key=aliased;}
        var value=this.Number(key);
        if(value.Shown is not null||value.OnlyShown){throw Refuse("割り算の結果でまとめています。先に ROUND か CAST で桁を決めてください。");}
        if(value.Kind==MySqlKind.Bytes){throw Refuse("バイト列での GROUP BY は、SQL Server では後ろの 0 を区別しないため、変換できません。");}
        if(value.Kind==MySqlKind.Text&&value.Label!=Known(value.Collation)){throw Refuse("文字の計算の結果を、照合順序を決めずに GROUP BY に使っています。");}
        if(IsTrimmed(key)&&Unpadded(value) is{} padded){scope.Padded[value.Sql]=padded.Sql;}
        return value.Literal is null&&value.Kind!=MySqlKind.Null?value.Sql:throw Refuse("GROUP BY に、決まった値を書いています。");
    }
    // MySQL は、まとめる列から1つに決まる列なら、GROUP BY に書かずに使える。決まることを確かめて、GROUP BY へ足す。
    private void Depend(Scope scope,List<string> keys){
        var known=scope.Rows.SelectMany(row=>row.Columns.Where(column=>keys.Contains(column.Value.Sql)).Select(column=>(row,column.Name))).ToHashSet();
        for(var grown=true;grown;){
            grown=false;
            foreach(var row in scope.Rows){
                if(row.Table is{PrimaryKey:{Length:>0} primary}&&primary.All(name=>known.Contains((row,name)))){
                    foreach(var column in row.Columns){grown|=known.Add((row,column.Name));}
                }
            }
            foreach(var (from,to) in scope.Equal){
                if(known.Contains(from)){grown|=known.Add(to);}
            }
        }
        foreach(var (row,column,sql) in scope.Uses){
            if(keys.Contains(sql)){continue;}
            if(!known.Contains((row,column))){throw Refuse($"列 {column} が、GROUP BY の列から1つに決まりません。どの行の値になるかが決まりません。");}
            keys.Add(sql);
        }
    }
    // AND でつないだ「列=列」を集める。
    private bool Follow(MySqlExpression condition,Row? joined){
        if(condition is MySqlBinary{Operator:"AND"} both){return this.Follow(both.Left,joined)&this.Follow(both.Right,joined);}
        if(condition is not MySqlBinary{Operator:"=",Left:MySqlName first,Right:MySqlName second}||this.Place(first) is not{} left||this.Place(second) is not{} right){return false;}
        // 左外部結合では、左の列が決まれば右の列が決まる。逆は言えない。
        if(joined is null||right.Row==joined){this.scope!.Equal.Add((left,right));}
        if(joined is null||left.Row==joined){this.scope!.Equal.Add((right,left));}
        return true;
    }
    private (Row Row,string Column)? Place(MySqlName name){
        if(name.Parts.Length==1&&this.variables.ContainsKey(name.Parts[0])){return null;}
        var found=this.scope!.Rows.Where(row=>name.Parts.Length==1||row.Alias.Equals(name.Parts[^2],StringComparison.OrdinalIgnoreCase))
            .SelectMany(row=>row.Columns.Where(column=>column.Name.Equals(name.Parts[^1],StringComparison.OrdinalIgnoreCase)).Select(column=>(row,column.Name))).ToArray();
        return found is [var only]?only:null;
    }

    // ---- FROM ----
    private string Source(MySqlSource source){
        var scope=this.scope!;
        switch(source){
            case MySqlTableSource table:{
                if(table.Schema is not null&&!table.Schema.Equals(context.Database,StringComparison.OrdinalIgnoreCase)){throw Refuse($"別の DB の表 {table.Schema}.{table.Name} を読みます。");}
                if(table.Schema is null){
                    for(var at=scope;at is not null;at=at.Outer){
                        if(at.Tables.TryGetValue(table.Name,out var common)){return Placed(common,table.Alias);}
                    }
                }
                this.Reads=true;
                var relation=this.Relation(table.Name)??throw Refuse($"表かビュー {table.Name} を取り込まないため、これを読む定義も取り込みません。");
                var row=new Row(table.Alias,relation);
                foreach(var (name,type) in relation.Columns){row.Columns.Add((name,Shape(type) with{Sql=Quote(table.Alias)+"."+Quote(name),OnlyShown=relation.Unstable.Contains(name)}));}
                Add(row);
                return $"{relation.Text} AS {Quote(table.Alias)}";
            }
            case MySqlDerivedSource derived:{
                // 同じ FROM のほかの表は、中からは見えない。
                this.scope=scope.Outer;
                MySqlOutput output;
                try{output=this.Derived(derived.Query,derived.Columns);}
                finally{this.scope=scope;}
                return Placed(output,derived.Alias);
            }
            case MySqlJoin join:{
                var left=this.Source(join.Left);
                var before=scope.Rows.Count;
                var right=this.Source(join.Right);
                if(join.Right is MySqlJoin){right="("+right+")";}
                var condition=join.On is null?null:this.Condition(join.On);
                if(join.On is not null){
                    var joined=join.Kind=="INNER"?null:join.Kind=="LEFT"?scope.Rows.Count==before+1?scope.Rows[^1]:null:before==1?scope.Rows[0]:null;
                    if(join.Kind=="INNER"||joined is not null){
                        // 外部結合は、条件が「列=列」だけのときに限る。ほかの条件があると、行が見つかるかどうかが別の列でも変わる。
                        var count=scope.Equal.Count;
                        if(!this.Follow(join.On,joined)&&joined is not null){scope.Equal.RemoveRange(count,scope.Equal.Count-count);}
                    }
                }
                foreach(var name in join.Using){
                    var found=new[]{scope.Rows.Take(before),scope.Rows.Skip(before)}.Select(rows=>rows.SelectMany(static row=>row.Columns).Where(column=>column.Name.Equals(name,StringComparison.OrdinalIgnoreCase)).ToArray()).ToArray();
                    if(found[0] is not [var first]||found[1] is not [var second]){throw Refuse($"USING の列 {name} が、1つに決まりません。");}
                    condition=(condition is null?"":condition+" AND ")+this.Compare("=",first.Value,second.Value).Sql;
                    scope.Merged[name]=(join.Kind=="RIGHT"?second:first).Value;
                }
                if(condition is null){return join.Kind=="INNER"?left+" CROSS JOIN "+right:throw Refuse("条件の無い外部結合は読めません。");}
                return $"{left} {join.Kind} JOIN {right} ON {condition}";
            }
        }
        throw Refuse("FROM のこの形は読めません。");

        void Add(Row row){
            if(scope.Rows.Any(other=>other.Alias.Equals(row.Alias,StringComparison.OrdinalIgnoreCase))){throw Refuse($"同じ名前の表 {row.Alias} が、FROM に2つあります。");}
            scope.Rows.Add(row);
        }
        string Placed(MySqlOutput output,string alias){
            scope.LooksUp|=output.LooksUp;
            var row=new Row(alias,null);
            foreach(var (name,value) in output.Columns){
                if(row.Columns.Any(column=>column.Name.Equals(name,StringComparison.OrdinalIgnoreCase))){throw Refuse($"{alias} の列の名前 {name} が重なっています。");}
                row.Columns.Add((name,value with{Sql=Quote(alias)+"."+Quote(name),Literal=null,Weakness=value.Kind==MySqlKind.Text?2:value.Weakness}));
            }
            Add(row);
            return (output.IsNamed?output.Sql:"("+output.Sql+")")+" AS "+Quote(alias);
        }
    }
}
