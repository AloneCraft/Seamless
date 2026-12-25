using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlTranslation;
using Pg=PgSqlParser;

namespace Seamless.Database.PostgreSql;

/// <summary>関数と手続きを C# の本体へ訳す。中身が1つの SELECT か式の LANGUAGE sql の関数は、ここで訳す。ほかは <see cref="PlpgsqlTranslator"/> が文ごとに訳す。</summary>
internal static class PgRoutineTranslator{
    private sealed record Source(PgSyntax Syntax,Pg.SelectStmt? Query,Pg.Node? Value,string[] SearchPath,bool IsStrict);

    internal static TranslatedScalarFunction Scalar(RoutineCatalog routine,TranslationCatalog catalog)=>
        Translate<TranslatedScalarFunction>(()=>{
            var header=Header(routine);
            if(header.Language!="sql"){return PlpgsqlTranslator.Scalar(routine,catalog,header);}
            var names=CSharpDatabaseGenerator.RoutineParameterNames(routine,hasReceiver:true);
            var source=Read(header);
            var binder=Binder(routine,catalog,source,names);
            // 並べ替えだけがある問い合わせは、先頭の行の値が答えになる。
            if(source.Query is{SortClause.Count:>0,LimitCount:null} sorted){
                sorted.LimitCount=new(){AConst=new(){Ival=new(){Ival=1}}};
                sorted.LimitOption=Pg.LimitOption.Count;
            }
            var output=routine.ReturnType!;
            var target=SqlServerRoutineCompiler.ExpressionType(output,catalog.DatabaseCollation);
            // 行が無ければ NULL。並べ替えも無いのに2行以上あるときは、元の DB でもどの行か決まらないので、エラーで止める。
            var value=binder.Routine(source.Query,source.Value,PgType.Of(target)!);
            if(binder.Warnings.Count>0){return new(null,binder.Warnings[0].Message,false);}
            var result=new CSharpEmitter{TextRules=catalog.TextRules}.ScalarResult(value.Type==target?value:new BoundConvert(value,target,-1));
            if(output.RuntimeType==typeof(SqlServer.Types.Bit)){
                const string bit="global::Seamless.Database.SqlServer.Types.Bit";
                result=$"({result}) switch{{true=>{bit}.One,false=>{bit}.Zero,_=>({bit}?)null}}";
            }
            return new(Guard(routine,source,names,"return null;")+$"return {result};",null,false);
        },static reason=>new(null,reason,false));

    internal static TranslatedTableFunction Table(RoutineCatalog routine,IReadOnlyList<ColumnCatalog> columns,TranslationCatalog catalog,IReadOnlyDictionary<string,string> names,string rowType)=>
        Translate<TranslatedTableFunction>(()=>{
            var header=Header(routine);
            if(header.Language!="sql"){return PlpgsqlTranslator.Table(routine,columns,catalog,header,names,rowType);}
            var source=Read(header);
            var binder=Binder(routine,catalog,source,names);
            DatabaseType[] types=[..columns.Select(static column=>column.Type)];
            SqlTypeDescriptor[] targets=[..types.Select(type=>SqlServerRoutineCompiler.ExpressionType(type,catalog.DatabaseCollation))];
            var select=binder.Rows(source.Query??throw new TranslationUnsupportedException("PGF001","行を返す関数の中身が、SELECT ではありません。",1,1),[..targets.Select(static type=>PgType.Of(type)!)]);
            if(binder.Warnings.Count>0){return new(null,binder.Warnings[0].Message);}
            var unique=RowRepetition.ReturnsSet(select);
            for(var index=0;index<targets.Length;index++){
                var item=select.SelectItems[index];
                // 目録と違う型の列は、値を変えて返すので、重ならないことの証明に使えない。
                unique&=SqlViewTranslator.SameType(item.Expression.Type,targets[index]);
                if(item.Expression.Type!=targets[index]){select.SelectItems[index]=item with{Expression=new BoundConvert(item.Expression,targets[index],-1)};}
            }
            var rows=new CSharpEmitter(tableRoutine:true){TextRules=catalog.TextRules}.TableRoutineRows(select,rowType,types);
            var empty=$"global::System.Linq.Enumerable.Empty<{rowType}>()";
            if(unique){(rows,empty)=($"global::Seamless.Linq.Set.Distinct({rows})",$"global::Seamless.Linq.Set.Distinct({empty})");}
            return new(Guard(routine,source,names,$"return {empty};")+$"return {rows};",null){ReturnsUniqueRows=unique};
        },static reason=>new(null,reason));

    // STRICT の関数は、引数が1つでも NULL なら、中身を実行しない。
    private static string Guard(RoutineCatalog routine,Source source,IReadOnlyDictionary<string,string> names,string skip)=>
        source.IsStrict&&routine.Parameters.Count>0?$"if({string.Join("||",routine.Parameters.Select(parameter=>names[parameter.Name]+" is null"))}){{{skip}}}":"";

    private static T Translate<T>(Func<T> translate,Func<string,T> refuse){
        try{return translate();}catch(TranslationUnsupportedException error){return refuse(Reason(error));}
    }
    internal static string Reason(TranslationUnsupportedException error)=>$"{error.Message}({error.Diagnostic.Line}行 {error.Diagnostic.Column}文字目)";
    private static PgBinder Binder(RoutineCatalog routine,TranslationCatalog catalog,Source source,IReadOnlyDictionary<string,string> names){
        var values=new Dictionary<string,PgValue>(StringComparer.Ordinal);
        foreach(var parameter in routine.Parameters.OrderBy(static parameter=>parameter.Ordinal)){
            var type=SqlServerRoutineCompiler.ExpressionType(parameter.Type,catalog.DatabaseCollation);
            var name=names[parameter.Name];
            var code=type.Name=="date"?$"global::Seamless.Database.SqlServer.Functions.SqlTemporal.FromDateOnly({name})":$"({SqlTypeRules.ClrType(type)}){name}";
            var value=new PgValue(new BoundLiteral(code,type),PgType.Of(type)??throw new TranslationUnsupportedException("PGF002",$"引数 {parameter.Name[1..]} の型は、式の中で使えません。",1,1));
            values.Add("$"+(values.Keys.Count(static key=>key[0]=='$')+1).ToString(global::System.Globalization.CultureInfo.InvariantCulture),value);
            values.TryAdd(parameter.Name[1..],value);
        }
        return new(catalog,source.Syntax){Parameters=values,FunctionName=routine.Name,SearchPath=source.SearchPath};
    }
    /// <summary>定義から、言語と指定と本体を読む。</summary>
    internal static PgRoutineHeader Header(RoutineCatalog routine){
        var text=new PgSyntax(routine.Definition!);
        var function=text.Function();
        string? body=null;
        var language="sql";
        var (isStrict,isOwner)=(false,false);
        string[] path=[];
        foreach(var option in function.Options.Select(static node=>node.DefElem)){
            switch(option.Defname){
                case "as" when option.Arg.List is{Items:[{String.Sval:var written}]}:body=written;break;
                case "strict":isStrict=option.Arg.Boolean.Boolval;break;
                case "security":isOwner=option.Arg.Boolean.Boolval;break;
                case "language":language=option.Arg.String.Sval;break;
                case "set" when option.Arg.VariableSetStmt is{Name:"search_path",Kind:Pg.VariableSetKind.VarSetValue} setting:path=[..setting.Args.Select(static argument=>argument.AConst.Sval.Sval)];break;
                case "set":throw new TranslationUnsupportedException("PGF001",$"中だけの設定 {option.Arg.VariableSetStmt?.Name} は、変換できません。",1,1);
            }
        }
        if(language is not("sql" or "plpgsql")){throw new TranslationUnsupportedException("PGF001",$"{language} で書いた物は、変換できません。",1,1);}
        return new(text,function,language,body??routine.Definition!,body is not null,path,isStrict,isOwner);
    }
    private static Source Read(PgRoutineHeader header){
        if(header.HasBody){
            var inner=new PgSyntax(header.Body);
            return new(inner,inner.Query(),null,header.SearchPath,header.IsStrict);
        }
        return header.Function.SqlBody switch{
            {ReturnStmt.Returnval:{} value}=>new(header.Text,null,value,header.SearchPath,header.IsStrict),
            {List.Items:[{List.Items:[{SelectStmt:{} query}]}]}=>new(header.Text,query,null,header.SearchPath,header.IsStrict),
            _=>throw new TranslationUnsupportedException("PGF001","1つの SELECT 文か式だけの関数ではありません。",1,1)
        };
    }
}
