using Google.Protobuf;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlTranslation;
using Pg=PgSqlParser;

namespace Seamless.Database.PostgreSql;

/// <summary>ほかの表と組んだ書き込みと ON CONFLICT を、同じ結果になる、1つの表だけの書き込みへ直す部分。</summary>
internal sealed partial class PlpgsqlTranslator{
    private static string AliasOf(Pg.RangeVar table)=>table.Alias?.Aliasname??table.Relname;
    private static Pg.Node Name(params string[] parts)=>new(){ColumnRef=new(){Fields={parts.Select(static part=>new Pg.Node{String=new(){Sval=part}})}}};
    private static Pg.Node All(params Pg.Node[] conditions)=>conditions is [var only]?only:new(){BoolExpr=new(){Boolop=Pg.BoolExprType.AndExpr,Args={conditions}}};
    private static Pg.Node Equal(Pg.Node left,Pg.Node right)=>new(){AExpr=new(){Kind=Pg.A_Expr_Kind.AexprOp,Name={new Pg.Node{String=new(){Sval="="}}},Lexpr=left,Rexpr=right,Location=-1}};
    private static Pg.SelectStmt Select(Pg.Node value,IEnumerable<Pg.Node> from,Pg.Node? where)=>
        new(){TargetList={new Pg.Node{ResTarget=new(){Val=value}}},FromClause={from},WhereClause=where?.Clone(),Op=Pg.SetOperation.SetopNone,LimitOption=Pg.LimitOption.Default};
    private static Pg.Node Exists(IEnumerable<Pg.Node> from,Pg.Node? where)=>
        new(){SubLink=new(){SubLinkType=Pg.SubLinkType.ExistsSublink,Subselect=new(){SelectStmt=Select(new(){AConst=new(){Ival=new(){Ival=1},Location=-1}},from.Select(static node=>node.Clone()),where)}}};
    private static IEnumerable<Pg.Node> Conditions(Pg.Node? node)=>node switch{
        null=>[],
        {BoolExpr:{Boolop:Pg.BoolExprType.AndExpr} and}=>and.Args.SelectMany(Conditions),
        _=>[node]
    };

    // ---- ほかの表と組んだ書き込み ----
    // USING の行が1つでもあれば消す。何行あっても、消えるのは1回。
    private static Pg.DeleteStmt Unjoined(Pg.DeleteStmt delete){
        if(delete.UsingClause.Count==0){return delete;}
        var single=delete.Clone();
        single.UsingClause.Clear();
        single.WhereClause=Exists(delete.UsingClause,delete.WhereClause);
        return single;
    }
    // FROM の行が1つに決まるときだけ、値を、その行から読む副問い合わせにする。
    private Pg.UpdateStmt Unjoined(PlSql sql,Pg.UpdateStmt update){
        if(update.FromClause.Count==0){return update;}
        if(update.FromClause is not [{RangeVar:{} source}]||this.Relation(source.Schemaname,source.Relname) is not{IsView:false,PrimaryKey:{Count:>0} keys} other){
            throw this.Unsupported(sql.Start,"UPDATE の FROM は、主キーのある表を1つだけ書いた形だけを変換できます。");
        }
        var alias=AliasOf(source);
        var target=this.Relation(update.Relation.Schemaname,update.Relation.Relname);
        if(!keys.All(key=>Conditions(update.WhereClause).Any(condition=>condition.AExpr is{Kind:Pg.A_Expr_Kind.AexprOp,Name:[{String.Sval:"="}],Lexpr:{} left,Rexpr:{} right}
            &&(IsKey(left,key)&&!Reads(right)||IsKey(right,key)&&!Reads(left))))){
            throw this.Unsupported(sql.Start,"UPDATE の FROM の行が、1行に決まりません。元の DB では、どの行の値が入るかが決まらないため、変換できません。FROM の表の主キーの全部の列を、= で結ぶと変換できます。");
        }
        var single=update.Clone();
        single.FromClause.Clear();
        single.WhereClause=Exists(update.FromClause,update.WhereClause);
        foreach(var item in single.TargetList.Select(static item=>item.ResTarget).Where(item=>item.Val.SetToDefault is null&&item.Val.MultiAssignRef is null&&Reads(item.Val))){
            item.Val=new(){SubLink=new(){SubLinkType=Pg.SubLinkType.ExprSublink,Subselect=new(){SelectStmt=Select(item.Val,[update.FromClause[0].Clone()],update.WhereClause)}}};
        }
        return single;

        bool IsKey(Pg.Node node,string key)=>node.ColumnRef is{} reference&&reference.Fields is [..,{String.Sval:var name}]&&name==key&&Belongs(reference);
        bool Reads(Pg.Node node)=>References(node).Any(Belongs);
        // FROM の表の列か。名前だけの列は、両方の表にあれば元の DB がエラーにするので、片方だけを調べればよい。
        bool Belongs(Pg.ColumnRef reference)=>reference.Fields switch{
            [{String.Sval:var name}]=>other.Columns.Any(column=>column.Name==name)&&target?.Columns.Any(column=>column.Name==name)!=true,
            [..,{String.Sval:var table},_]=>table==alias,
            _=>true
        };
    }

    // ---- ON CONFLICT ----
    // 重なる行があるかを先に調べて、足すか、直すか、何もしないかを決める。
    private void Conflicting(PlSql sql,PgSyntax text,Pg.InsertStmt insert){
        var conflict=insert.OnConflictClause;
        var (relation,table,_)=this.WriteTarget(sql,insert.Relation);
        if(insert.SelectStmt?.SelectStmt?.ValuesLists is not [{List.Items:{} values}]||values.Any(static value=>value.SetToDefault is not null)){throw Refused("1行の VALUES で、DEFAULT の無い形だけを変換できます。");}
        if(insert.ReturningClause is not null||sql.Targets is not null){throw Refused("RETURNING の付いた形は、変換できません。");}
        // 元の DB は、足す値を、重なるかどうかに関わらず1回だけ計算する。計算のエラーと、呼ぶたびに変わる値を、同じにできる形だけを通す。
        if(values.Any(static value=>value is not({ColumnRef:not null} or{AConst:not null} or{SqlvalueFunction:not null} or{TypeCast.Arg.AConst:not null}))){throw Refused("変数と定数のほかの値を足す形は、変換できません。式の答えを先に変数へ入れると、変換できます。");}
        // 重なって足されなかった行も、元の DB は CHECK を確かめ、番号を1つ進める。
        if(table.CheckConstraints.Count>0||this.Issues(relation).Any(issue=>issue.Code=="POSTGRESQL_CONSTRAINT"&&issue.Difference.Contains("CHECK",StringComparison.Ordinal))){throw Refused("CHECK のある表では、重なった行でもエラーになることがあり、同じにできません。");}
        string[] names=[..(insert.Cols.Count>0?insert.Cols.Select(static column=>column.ResTarget.Name):relation.Columns.Select(static column=>column.Name)).Take(values.Count)];
        if(table.Columns.FirstOrDefault(column=>(column.IsIdentity||column.DefaultExpression is{Operation:SqlConstraintOperation.NextSequence})&&!names.Contains(column.Name)) is{} numbered){
            throw Refused($"番号の列 {numbered.Name} がある表では、重なった行でも番号が1つ進み、同じにできません。");
        }
        if(names.Length!=values.Count||values.Any(value=>References(value).Any(reference=>reference.Fields is not [{String.Sval:var name}]?reference.Fields.Any(static field=>field.String is null)||reference.Fields[0].String.Sval==AliasOf(insert.Relation)
            :relation.Columns.Any(column=>column.Name==name)))){
            throw Refused("足す値の中の名前が、表の列の名前と重なっています。変数の名前を変えると、変換できます。");
        }
        var written=names.Zip(values).ToDictionary(static pair=>pair.First,static pair=>pair.Second,StringComparer.Ordinal);
        var updates=conflict.Action==Pg.OnConflictAction.OnconflictUpdate;
        string[][] keys=conflict.Infer is{} chosen?[Chosen(chosen)]:[..UniqueKeys(table).Select(static key=>key.Columns)];
        if(conflict.Infer is not null&&!UniqueKeys(table).Any(key=>key.Columns.ToHashSet(StringComparer.Ordinal).SetEquals(keys[0]))){throw Refused("書いた列に、取り込んだ一意の決まりがありません。");}
        // NULL どうしを重なりと見なすかは、決まりごとに違う。
        if(keys.SelectMany(static key=>key).FirstOrDefault(name=>table.Columns.Single(column=>column.Name==name).Type.IsNullable) is{} open){throw Refused($"重なりを調べる列 {open} が NULL を許すため、変換できません。");}
        if(conflict.Infer is null&&this.Issues(relation).Any(static issue=>issue.Kind==CompatibilityObjectKind.Constraint)){throw Refused("取り込めなかった制約か索引がある表では、どの列の重なりかを書いた形だけを変換できます。");}
        if(keys.SelectMany(static key=>key).FirstOrDefault(name=>!written.ContainsKey(name)) is{} missing){throw Refused($"重なりを調べる列 {missing} の値が、書かれていません。");}
        var alias=AliasOf(insert.Relation);
        var plain=insert.Clone();
        plain.OnConflictClause=null;
        Pg.Node[] same=[..keys.Select(key=>All([..key.Select(name=>Equal(Name(alias,name),written[name].Clone()))]))];
        if(!updates){
            // 重ならないときだけ1行になる SELECT から足す。
            var condition=new Pg.Node{BoolExpr=new(){Boolop=Pg.BoolExprType.NotExpr,Args={Exists([new(){RangeVar=insert.Relation}],same is [var only]?only:new(){BoolExpr=new(){Boolop=Pg.BoolExprType.OrExpr,Args={same}}})}}};
            foreach(var name in names){
                // 元の DB は、重なるかどうかより先に、NULL と長さと範囲を確かめる。
                if(keys.Any(key=>key.Contains(name))){this.Certain(sql,text,relation,table,name,written[name],mayBeNull:keys.Length==1);}
                else{this.Certain(sql,text,relation,table,name,written[name],mayBeNull:false);}
            }
            var select=new Pg.SelectStmt{WhereClause=condition,Op=Pg.SetOperation.SetopNone,LimitOption=Pg.LimitOption.Default};
            select.TargetList.AddRange(names.Select(name=>new Pg.Node{ResTarget=new(){Name=name,Val=this.Typed(sql,relation,table,name,written[name])}}));
            plain.SelectStmt=new(){SelectStmt=select};
            this.Insert(sql,text,plain);
            return;
        }
        var update=new Pg.UpdateStmt{Relation=insert.Relation.Clone(),WhereClause=All([..Conditions(same[0]).Select(static node=>node.Clone()),..conflict.WhereClause is{} where?new[]{Replaced(where)}:[]])};
        var direct=new HashSet<string>(StringComparer.Ordinal);
        foreach(var item in conflict.TargetList){
            var set=item.Clone();
            if(set.ResTarget.Val is{ColumnRef.Fields:[{String.Sval:"excluded"},{String.Sval:var name}]}&&written.TryGetValue(name,out var value)
                &&this.WriteColumn(sql,relation,table,name).Type==this.WriteColumn(sql,relation,table,set.ResTarget.Name).Type){
                // 同じ型の列へそのまま入れるので、入らない値は、直すときにもエラーになる。
                direct.Add(name);
                set.ResTarget.Val=value.Clone();
            }else{set.ResTarget.Val=Replaced(set.ResTarget.Val);}
            update.TargetList.Add(set);
        }
        foreach(var name in names.Where(name=>!direct.Contains(name))){this.Certain(sql,text,relation,table,name,written[name],mayBeNull:keys[0].Contains(name));}
        var binder=this.Binder(text);
        var test=Select(Exists([new(){RangeVar=insert.Relation}],same[0]),[],null);
        this.Open($"if({this.emitter.ConditionResult(this.Bound(binder,sql.Text,()=>binder.Test(test)))})");
        this.Update(sql,text,update);
        this.indent--;
        this.Open("}else");
        this.Insert(sql,text,plain);
        this.Close();

        // EXCLUDED.列 を、足そうとした値に置き換える。
        Pg.Node Replaced(Pg.Node node){
            var copy=node.Clone();
            foreach(var part in PgSyntax.Parts(copy).OfType<Pg.Node>().Where(static part=>part.ColumnRef is{Fields:[{String.Sval:"excluded"},_]}).ToArray()){
                var name=part.ColumnRef.Fields[1].String?.Sval??"";
                if(!written.TryGetValue(name,out var value)){throw Refused("書いていない列を、EXCLUDED で読んでいます。");}
                part.TypeCast=this.Typed(sql,relation,table,name,value,always:true).TypeCast;
            }
            return copy;
        }
        string[] Chosen(Pg.InferClause infer){
            if(infer.Conname.Length>0){return UniqueKeys(table).FirstOrDefault(key=>key.Name==infer.Conname).Columns??throw Refused($"制約 {infer.Conname} を、取り込んでいません。");}
            return infer.WhereClause is null&&infer.IndexElems.All(static item=>item.IndexElem is{Expr:null,Collation.Count:0,Opclass.Count:0})?[..infer.IndexElems.Select(static item=>item.IndexElem.Name)]
                :throw Refused("一部の行だけの索引や、式の索引での重なりは、変換できません。");
        }
        TranslationUnsupportedException Refused(string reason)=>this.Unsupported(sql.Start,"INSERT の ON CONFLICT は、"+reason);
    }
    private IEnumerable<CompatibilityIssue> Issues(CatalogRelation relation)=>
        this.database!.ImportIssues!.Where(issue=>issue.Schema==relation.Schema&&(issue.Name==relation.Name||issue.Difference.StartsWith(relation.Name+" の",StringComparison.Ordinal)));
    private static IEnumerable<(string Name,string[] Columns)> UniqueKeys(TableCatalog table)=>
        (table.PrimaryKey is{} primary?new[]{(primary.Name,primary.Columns)}:[]).Concat(table.UniqueKeys.Select(static key=>(key.Name,key.Columns)))
            .Concat((table.AdditionalIndexes??[]).Where(static index=>index.Definition!.IsUnique).Select(static index=>(index.Name,(IReadOnlyList<KeyColumnCatalog>)index.Definition!.Keys)))
            .Select(static key=>(key.Item1,(string[])[..key.Item2.Select(static column=>column.Name)]));
    // 足そうとした値が、列の型へ必ず入ることを確かめる。入らない値は、重なっていても元の DB がエラーにする。
    private void Certain(PlSql sql,PgSyntax text,CatalogRelation relation,TableCatalog table,string name,Pg.Node value,bool mayBeNull){
        var type=this.WriteColumn(sql,relation,table,name).Type;
        var binder=this.Binder(text);
        var known=this.Bound(binder,sql.Text,()=>binder.Single(Select(value,[],null)));
        var isNull=value.AConst is{Isnull:true};
        var isConstant=value.AConst is{Isnull:false};
        if(!mayBeNull&&!isConstant&&!table.Columns.Single(column=>column.Name==name).Type.IsNullable||isNull&&!table.Columns.Single(column=>column.Name==name).Type.IsNullable){
            throw this.Unsupported(sql.Start,$"INSERT の ON CONFLICT は、NULL を断る列 {name} の値が NULL になりうるため、変換できません。元の DB は、重なっていてもエラーにします。");
        }
        if(isNull||isConstant&&known.Literal is{} literal&&Fits(literal)){return;}
        if(value.AConst is{ValCase:Pg.A_Const.ValOneofCase.Sval}&&!type.IsText){
            // その型の値として読めなければ、ここで断る。
            this.Bound(binder,sql.Text,()=>binder.Routine(null,value,type));
            return;
        }
        var from=known.Type;
        if(from.Name==type.Name&&(type.Length<0||from.Length>=0&&from.Length<=type.Length)&&(!type.IsNumeric||type.Scale<0||from.Scale>=0&&from.Scale<=type.Scale&&from.Precision-from.Scale<=type.Precision-type.Scale)
            ||from.IsInteger&&type.IsInteger&&from.Rank<=type.Rank||from.IsText&&type.IsText&&type.Length<0){return;}
        throw this.Unsupported(sql.Start,$"INSERT の ON CONFLICT は、列 {name} ({type}) に入りきらない値 ({from}) がありうるため、変換できません。元の DB は、重なっていてもエラーにします。");

        bool Fits(string literal)=>type.IsText?type.Length<0||PostgreSqlFunctions.Length(literal)<=type.Length:type.IsInteger&&type.Name!="int2"||type.IsNumeric&&type.Precision-type.Scale>=literal.Length;
    }
    // SELECT の列に書いた文字の定数は、入れる列の型で読む。
    private Pg.Node Typed(PlSql sql,CatalogRelation relation,TableCatalog table,string name,Pg.Node value,bool always=false){
        if(!always&&value.AConst is null){return value.Clone();}
        var type=this.WriteColumn(sql,relation,table,name).Type;
        if(always&&type is{IsText:true,Length:>=0}){throw this.Unsupported(sql.Start,$"INSERT の ON CONFLICT は、長さの決まった列 {name} の EXCLUDED を、式の中で使えません。");}
        if(!always&&type.IsText){return value.Clone();}
        var written=new Pg.TypeName{Names={new Pg.Node{String=new(){Sval="pg_catalog"}},new Pg.Node{String=new(){Sval=type.Name}}},Typemod=-1,Location=-1};
        if(type.IsNumeric&&type.Scale>=0){written.Typmods.AddRange(new[]{type.Precision,type.Scale}.Select(static number=>new Pg.Node{AConst=new(){Ival=new(){Ival=number},Location=-1}}));}
        return new(){TypeCast=new(){Arg=value.Clone(),TypeName=written,Location=-1}};
    }
}
