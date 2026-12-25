using System.Collections;
using System.Globalization;
using Google.Protobuf;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;
using Pg=PgSqlParser;

namespace Seamless.Database.PostgreSql;

internal sealed partial class PlpgsqlTranslator{
    private static bool IsWrite(PlStatement statement)=>statement is PlSql{Kind:not("select" or "with")};

    private void Sql(PlSql sql){
        var text=this.Text("",sql.Text);
        var node=text.Statement();
        if(node.SelectStmt is{} query){
            if(sql.Targets is not null){this.Into(sql,text,query);}
            // 手続き言語の中の、行を返すだけの SELECT は、元の DB でもエラーになる。
            else if(this.header.Language!="sql"){throw this.Unsupported(sql.Start,"結果を受け取らない SELECT です。元の DB でもエラーになります。");}
            else{this.Perform(text,sql.Text);}
            return;
        }
        if(!this.isProcedure){throw this.Unsupported(sql.Start,"関数の中の書き込みは、変換できません。手続きにすると、変換できます。");}
        switch(node.NodeCase){
            case Pg.Node.NodeOneofCase.InsertStmt:this.Insert(sql,text,node.InsertStmt);return;
            case Pg.Node.NodeOneofCase.UpdateStmt:this.Update(sql,text,node.UpdateStmt);return;
            case Pg.Node.NodeOneofCase.DeleteStmt:this.Delete(sql,text,node.DeleteStmt);return;
            case Pg.Node.NodeOneofCase.CallStmt:this.Call(sql,text,node.CallStmt.Funccall);return;
            default:throw this.Unsupported(sql.Start,$"{sql.Kind.ToUpperInvariant()} の文は、変換できません。");
        }
    }

    // ---- 読む文 ----
    private void Into(PlSql sql,PgSyntax text,Pg.SelectStmt query){
        var isSorted=query.SortClause.Count>0;
        if(isSorted&&!sql.IsStrict&&query.LimitCount is null){
            query.LimitCount=new(){AConst=new(){Ival=new(){Ival=1}}};
            query.LimitOption=Pg.LimitOption.Count;
        }
        var binder=this.Binder(text,keepsOrder:true);
        var source=this.Bound(binder,sql.Text,()=>binder.Source(query));
        var rows=this.emitter.ReadAssignmentRows(source);
        rows=sql.IsStrict?$"{Support}Single({Taken(rows,2)})":isSorted?Taken(rows,1):$"{Support}First({Fetched(rows)})";
        var row=this.emitter.Variable("row");
        var (store,clear,record,shape)=this.Store(sql.Targets!,sql.Start,row,binder,source);
        this.Counted($"{(this.isProcedure?Window+".":Support)}Assign({rows},{row}=>{{{store}}})",sql.IsStrict?null:clear);
        if(record is null){return;}
        this.Line(shape!.Flag+"=true;");
        this.Contain(record,new(shape,true,false));
    }
    private void Perform(PgSyntax text,PlPiece piece){
        var binder=this.Binder(text,keepsOrder:true);
        var source=this.Bound(binder,piece,()=>binder.Source(text.Query()));
        this.Counted($"{Support}Count({Fetched(this.emitter.ReadAssignmentRows(source))})");
    }

    // ---- 書き込み ----
    private (CatalogRelation Relation,TableCatalog Table,string Target) WriteTarget(PlSql sql,Pg.RangeVar name){
        var relation=this.Relation(name.Schemaname,name.Relname);
        if(relation is null||!name.Inh){throw this.Unsupported(sql.Start,$"書き込む表 {name.Relname} が、取り込む物の中にありません。");}
        if(relation.IsView){throw this.Unsupported(sql.Start,$"ビュー {name.Relname} への書き込みは、変換できません。");}
        var table=this.database!.Schemas.Single(schema=>schema.Name==relation.Schema).Tables.Single(table=>table.Name==relation.Name);
        foreach(var issue in this.database.ImportIssues.Where(issue=>issue.Schema==relation.Schema)){
            if(issue.Kind==CompatibilityObjectKind.Trigger&&(issue.Difference.StartsWith(relation.Name+" のトリガーは",StringComparison.Ordinal)||issue.Difference.StartsWith(relation.Name+" の規則",StringComparison.Ordinal))){
                throw this.Unsupported(sql.Start,$"表 {relation.Name} には、取り込んでいないトリガーか規則があります。書き込みの結果が変わります。");
            }
            // エラーを受ける区間では、取り込んでいない制約の分だけ、通る道が変わる。
            if(this.regions>0&&issue.Kind==CompatibilityObjectKind.Constraint&&issue.Difference.StartsWith(relation.Name+" の",StringComparison.Ordinal)){
                throw this.Unsupported(sql.Start,$"表 {relation.Name} には、そのまま取り込めなかった制約 {issue.Name} があります。EXCEPTION の区間の中の書き込みは、変換できません。");
            }
        }
        return(relation,table,CSharpNames.String(relation.Schema)+","+CSharpNames.String(relation.Name));
    }
    private (CatalogColumn Column,PgType Type) WriteColumn(PlSql sql,CatalogRelation relation,TableCatalog table,string name){
        var column=relation.Columns.FirstOrDefault(column=>column.Name==name)??throw this.Unsupported(sql.Start,$"列 {name} が、表 {relation.Name} にありません。");
        var known=table.Columns.Single(item=>item.Name==name);
        if(known.IsIdentity){throw this.Unsupported(sql.Start,$"番号の列 {name} への書き込みは、変換できません。");}
        if(known.ComputedDefinition is not null){throw this.Unsupported(sql.Start,$"計算列 {name} への書き込みは、変換できません。");}
        return(column,this.ColumnType(column,sql.Start));
    }
    // 列に入れる値。目録の型と違うときだけ、その型にする。
    private string Stored(BoundExpression value,CatalogColumn column)=>CSharpEmitter.Typed(this.emitter.VariableResult(ForColumn(value,column)),CSharpEmitter.OutputType(column.Type));
    private static BoundExpression ForColumn(BoundExpression value,CatalogColumn column)=>value.Type==column.Type?value:new BoundConvert(value,column.Type,-1);

    private void Insert(PlSql sql,PgSyntax text,Pg.InsertStmt insert){
        if(insert.OnConflictClause is not null){throw this.Unsupported(sql.Start,"INSERT の ON CONFLICT は、変換できません。");}
        if(insert.WithClause is not null){throw this.Unsupported(sql.Start,"INSERT の前の WITH は、変換できません。SELECT の前に書いてください。");}
        if(insert.Override is Pg.OverridingKind.OverridingUserValue or Pg.OverridingKind.OverridingSystemValue){throw this.Unsupported(sql.Start,"INSERT の OVERRIDING は、変換できません。");}
        var (relation,table,target)=this.WriteTarget(sql,insert.Relation);
        if(insert.Cols.Any(static column=>column.ResTarget.Indirection.Count>0)){throw this.Unsupported(sql.Start,"列の一部への書き込みは、変換できません。");}
        var names=insert.Cols.Count>0?insert.Cols.Select(static column=>column.ResTarget.Name).ToArray():[..relation.Columns.Select(static column=>column.Name)];
        var values=insert.SelectStmt?.SelectStmt?.ValuesLists.Select(static row=>row.List.Items).ToArray()??[];
        List<string> written;
        string rows;
        if(insert.SelectStmt is null){
            // DEFAULT VALUES。
            written=[];
            rows=$"[{CSharpEmitter.RowValue([])}]";
        }else if(values.Length>0){
            if(values.Any(row=>row.Count>names.Length||row.Count!=values[0].Count)||insert.Cols.Count>0&&values[0].Count!=names.Length){throw this.Unsupported(sql.Start,"INSERT の列と値の数が違います。");}
            names=names[..values[0].Count];
            // DEFAULT と書いた列は、列を書かないのと同じ。
            var kept=Enumerable.Range(0,names.Length).Where(index=>values.Any(row=>row[index].SetToDefault is null)).ToArray();
            if(kept.Any(index=>values.Any(row=>row[index].SetToDefault is not null))){throw this.Unsupported(sql.Start,"一部の行だけの DEFAULT は、変換できません。");}
            written=[..kept.Select(index=>names[index])];
            var columns=kept.Select(index=>this.WriteColumn(sql,relation,table,names[index])).ToArray();
            var binder=this.Binder(text);
            rows="["+string.Join(",",values.Select(row=>CSharpEmitter.RowValue([..kept.Select((index,position)=>
                this.Stored(this.Bound(binder,sql.Text,()=>binder.Routine(null,row[index],columns[position].Type)),columns[position].Column))])))+"]";
        }else{
            var binder=this.Binder(text,keepsOrder:true);
            var source=this.Bound(binder,sql.Text,()=>binder.Source(insert.SelectStmt.SelectStmt));
            var types=binder.Types(source);
            if(types.Count>names.Length||insert.Cols.Count>0&&types.Count!=names.Length){throw this.Unsupported(sql.Start,"INSERT の列と値の数が違います。");}
            written=[..names[..types.Count]];
            var row=this.emitter.Variable("row");
            var items=written.Select((name,index)=>{
                var (column,type)=this.WriteColumn(sql,relation,table,name);
                var code=types.Count==1?row:string.Create(CultureInfo.InvariantCulture,$"{row}.Item{index+1}");
                return this.Stored(binder.Cast(new(new BoundLiteral(code,types[index].Descriptor),types[index]),type,-1).Expression,column);
            }).ToArray();
            rows=$"global::System.Linq.Enumerable.Select({this.emitter.ScalarAssignmentRows(source)},{row}=>{CSharpEmitter.RowValue(items)})";
        }
        if(written.Distinct(StringComparer.Ordinal).Count()!=written.Count){throw this.Unsupported(sql.Start,"同じ列に、2回書き込んでいます。");}
        foreach(var issue in this.database!.ImportIssues.Where(issue=>issue.Code=="POSTGRESQL_DEFAULT"&&issue.Schema==relation.Schema&&issue.Name==relation.Name&&!written.Contains(issue.Column!))){
            throw this.Unsupported(sql.Start,$"列 {issue.Column} の既定値を取り込んでいないため、値を省いた INSERT は、変換できません。");
        }
        this.Counted($"{Window}.Insert({target},[{string.Join(",",written.Select(CSharpNames.String))}],{rows})");
        var returned=Returning(insert);
        if(returned.Count==0){
            if(sql.Targets is not null){throw this.Unsupported(sql.Start,"INTO に入れる値がありません。");}
            return;
        }
        // 番号を1つ受け取る形だけは、最後に付いた番号で分かる。
        if(values.Length!=1||returned is not[{ResTarget.Val.ColumnRef.Fields:[{String.Sval:var name}]}]||sql.Targets is not[var single]||!table.Columns.Any(column=>column.Name==name&&column.IsIdentity)){
            throw this.Unsupported(sql.Start,"INSERT の RETURNING は、1行の VALUES で、番号の列を1つの変数へ入れる形だけを変換できます。");
        }
        var field=this.Scalar(single,sql.Start);
        var number=PgType.Numeric(19,0);
        var identity=this.Binder(text).Cast(new(new BoundLiteral($"{Window}.ScopeIdentity",number.Descriptor),number),field.Type,-1);
        this.Line($"{field.Code}={this.Code(identity.Expression,field.Type)};");
    }
    private static IList<Pg.Node> Returning(IMessage statement)=>statement switch{
        Pg.InsertStmt insert=>insert.ReturningClause?.Exprs??(IList<Pg.Node>)[],
        Pg.UpdateStmt update=>update.ReturningClause?.Exprs??(IList<Pg.Node>)[],
        Pg.DeleteStmt delete=>delete.ReturningClause?.Exprs??(IList<Pg.Node>)[],
        _=>[]
    };
    private void Update(PlSql sql,PgSyntax text,Pg.UpdateStmt update){
        if(update.FromClause.Count>0||update.WithClause is not null){throw this.Unsupported(sql.Start,"UPDATE の FROM と WITH は、変換できません。副問い合わせで書くと、変換できます。");}
        if(Returning(update).Count>0||sql.Targets is not null){throw this.Unsupported(sql.Start,"UPDATE の RETURNING は、変換できません。");}
        var (relation,table,target)=this.WriteTarget(sql,update.Relation);
        var columns=update.TargetList.Select(static item=>item.ResTarget).Select(item=>{
            if(item.Indirection.Count>0||item.Val.MultiAssignRef is not null||item.Val.SetToDefault is not null){throw this.Unsupported(sql.Start,"UPDATE の、DEFAULT、組の代入、列の一部の代入は、変換できません。");}
            return this.WriteColumn(sql,relation,table,item.Name);
        }).ToArray();
        // PostgreSQL は、一意のキーの重なりを1行ごとに調べる。行ごとに違う値を入れると、行の順によって途中でエラーになる。
        var keys=(table.PrimaryKey is{} primary?new[]{primary.Columns}:[]).Concat(table.UniqueKeys.Select(static key=>key.Columns))
            .Concat((table.AdditionalIndexes??[]).Where(static index=>index.Definition!.IsUnique).Select(static index=>(IReadOnlyList<KeyColumnCatalog>)index.Definition!.Keys))
            .SelectMany(static key=>key).Select(static column=>column.Name).ToHashSet(StringComparer.Ordinal);
        foreach(var item in update.TargetList.Select(static item=>item.ResTarget).Where(item=>keys.Contains(item.Name))){
            if(References(item.Val).Any(reference=>reference.Fields[^1].String is{} name&&relation.Columns.Any(column=>column.Name==name.Sval))){
                throw this.Unsupported(sql.Start,$"一意のキーの列 {item.Name} を、行の値から求めた値で変える UPDATE は、元の DB では行の順によってエラーになるため、変換できません。");
            }
        }
        var binder=this.Binder(text);
        var select=this.Bound(binder,sql.Text,()=>binder.Target(update.Relation,update.WhereClause,update.TargetList.Select((item,index)=>(item.ResTarget.Val,columns[index].Type))));
        for(var index=0;index<columns.Length;index++){select.SelectItems[index]=select.SelectItems[index] with{Expression=ForColumn(select.SelectItems[index].Expression,columns[index].Column)};}
        var (row,predicate,values)=this.emitter.TargetRow(select);
        this.Counted($"{Window}.UpdateWhere({target},({relation.RowType} {row})=>{predicate},{string.Join(",",columns.Select((column,index)=>$"(nameof({relation.RowType}.{column.Column.CSharpName}),{row}=>{values[index]})"))})");
    }
    private static IEnumerable<Pg.ColumnRef> References(IMessage node){
        if(node is Pg.ColumnRef reference){return [reference];}
        return node.Descriptor.Fields.InDeclarationOrder().Select(field=>field.Accessor.GetValue(node)).SelectMany(static value=>value switch{
            IMessage message=>[message],
            IList list=>list.OfType<IMessage>(),
            _=>[]
        }).SelectMany(References);
    }
    private void Delete(PlSql sql,PgSyntax text,Pg.DeleteStmt delete){
        if(delete.UsingClause.Count>0||delete.WithClause is not null){throw this.Unsupported(sql.Start,"DELETE の USING と WITH は、変換できません。副問い合わせで書くと、変換できます。");}
        if(Returning(delete).Count>0||sql.Targets is not null){throw this.Unsupported(sql.Start,"DELETE の RETURNING は、変換できません。");}
        var (relation,_,target)=this.WriteTarget(sql,delete.Relation);
        var binder=this.Binder(text);
        var (row,predicate,_)=this.emitter.TargetRow(this.Bound(binder,sql.Text,()=>binder.Target(delete.Relation,delete.WhereClause,[])));
        this.Counted($"{Window}.DeleteWhere({target},({relation.RowType} {row})=>{predicate})");
    }

    // ---- 手続きの呼び出し ----
    private void Call(PlSql sql,PgSyntax text,Pg.FuncCall call){
        string[] names=[..call.Funcname.Select(static part=>part.String.Sval)];
        if(sql.Targets is not null||names.Length>2){throw this.Unsupported(sql.Start,"この CALL は、変換できません。");}
        var found=(names.Length==2?[names[0]]:this.header.SearchPath).Select(schema=>this.database!.Schemas.FirstOrDefault(item=>item.Name==schema)?.Routines
            .FirstOrDefault(item=>item.Kind==RoutineKind.StoredProcedure&&item.Name==names[^1])).FirstOrDefault(static item=>item is not null)
            ??throw this.Unsupported(sql.Start,$"呼ぶ手続き {string.Join(".",names)} が、取り込む物の中にありません。");
        if(this.refused.Contains((found.SchemaName,found.Name))){throw this.Unsupported(sql.Start,$"呼ぶ手続き {found.SchemaName}.{found.Name} を、変換できません。");}
        var parameters=found.Parameters.OrderBy(static parameter=>parameter.Ordinal).ToArray();
        if(parameters.Length!=call.Args.Count){throw this.Unsupported(sql.Start,"CALL の引数を省く形は、変換できません。全部の引数を書いてください。");}
        if(call.Args.Any(static argument=>argument.NamedArgExpr is not null)){throw this.Unsupported(sql.Start,"名前を付けた引数は、変換できません。");}
        this.Calls.Add((found.SchemaName,found.Name));
        var arguments=new List<string>{CSharpNames.String(found.SchemaName),CSharpNames.String(found.Name)};
        var results=new List<string>();
        var binder=this.Binder(text);
        for(var index=0;index<parameters.Length;index++){
            var parameter=parameters[index];
            var type=this.TypeOf(parameter.Type,parameter.Name[1..]);
            var isOut=parameter.IsOutput&&this.IsOnlyOutput(found,index);
            arguments.Add($"(null,{(isOut?"null":this.Code(this.Bound(binder,sql.Text,()=>binder.Routine(null,call.Args[index],type)),type))})");
            if(!parameter.IsOutput){continue;}
            if(call.Args[index].ColumnRef is not{} reference||reference.Fields.Any(static field=>field.String is null)){throw this.Unsupported(sql.Start,$"出力の引数 {parameter.Name[1..]} には、変数を書いてください。");}
            var field=this.Scalar([..reference.Fields.Select(static field=>field.String.Sval)],sql.Start);
            var output=string.Create(CultureInfo.InvariantCulture,$"{Window}.Output<{TypeName(type)}>({index})");
            results.Add($"{field.Code}={this.Code(binder.Cast(new(new BoundLiteral(Read(output,type),type.Descriptor),type),field.Type,-1).Expression,field.Type)};");
        }
        this.Line($"{Window}.Execute({string.Join(",",arguments)});");
        foreach(var result in results){this.Line(result);}
    }
    private bool IsOnlyOutput(RoutineCatalog found,int index)=>new PgSyntax(found.Definition!).Function().Parameters[index].FunctionParameter.Mode==Pg.FunctionParameterMode.FuncParamOut;
}
