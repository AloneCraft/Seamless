using Seamless.Database.SqlServer;
using Seamless.Database.SqlTranslation;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using System.Text;
using CSharpSyntaxFactory=Microsoft.CodeAnalysis.CSharp.SyntaxFactory;
using CSharpIdentifierName=Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax;
using CSharpMemberAccess=Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax;

namespace Seamless.Database.Rdbms;

// [取込/ビューの訳] T-SQL 翻訳器の段階4(Document/refactoring-designs/20261115-T-SQL翻訳器.md)。
// 取り込むビューは型付き C# に訳し、訳せない定義は理由とともに報告する。
public static partial class CSharpDatabaseGenerator{
    private sealed class ViewPlan(GeneratedSourceFile? source,IReadOnlyList<CompatibilityIssue> issues,IReadOnlyList<GeneratedViewBinding> views){
        public GeneratedSourceFile? Source=>source;
        public IReadOnlyList<CompatibilityIssue> Issues=>issues;
        public IReadOnlyList<GeneratedViewBinding> Views=>views;
    }

    private static string Key(string schema,string name)=>schema+"."+name;

    private static ViewPlan TranslateViews(DatabaseCatalog catalog,IReadOnlyList<SchemaName> schemas,string typeNamespace,string containerType,ViewImportOptions options,bool managedImport){
        var collation=catalog.DefaultCollation??throw new InvalidOperationException($"DB '{catalog.Name}' の既定の照合順序が分からないため、ビューを訳せません。");
        var schemaIdentifiers=schemas.ToDictionary(static schema=>schema.Source.Name,static schema=>schema.Name,StringComparer.OrdinalIgnoreCase);
        // FROM に書ける表とビュー。
        var relations=new List<ViewTranslationRelation>();
        foreach(var schema in schemas){
            foreach(var table in schema.Tables){
                var relation=Relation(schema,table.Source.Name,table.Name,$"global::{typeNamespace}.Tables.{schema.Name}.{table.Name}",table.Columns,false);
                if(table.Source.PrimaryKey?.Columns is [var primary]
                    &&table.Columns.FirstOrDefault(column=>column.Source.Name==primary.Name) is
                        {Source:{ComputedDefinition:null,IsSynthetic:false,Type:{IsNullable:false,SqlTypeName:"tinyint" or "smallint" or "int" or "bigint"}}}){
                    relation=relation with{IntegralPrimaryKey=(primary.Name,$"global::{typeNamespace}.Keys.{schema.Name}.{table.Name}")};
                }
                relations.Add(relation);
            }
            foreach(var view in schema.Views){
                relations.Add(Relation(schema,view.Source.Name,view.Name,$"global::{typeNamespace}.Views.{schema.Name}.{view.Name}",view.Columns,true,managedImport));
            }
        }
        var viewsByKey=schemas.SelectMany(static schema=>schema.Views.Select(view=>(Key:Key(schema.Source.Name,view.Source.Name),Schema:schema.Source.Name,View:view.Source)))
            .ToDictionary(static item=>item.Key,static item=>item,StringComparer.OrdinalIgnoreCase);
        var candidates=viewsByKey.Values.Select(static item=>new ViewTranslationTarget(item.Schema,item.View)).ToList();
        var issues=new List<CompatibilityIssue>();
        // 訳せないビューを使うビューは、訳せても C# としてコンパイルできないので取り込めない。
        // 訳し直すたびに使えるビューが減るので、変わらなくなるまで繰り返す。
        while(true){
            var result=options.Translator.Translate(new(typeNamespace,containerType,collation,schemaIdentifiers,relations,candidates){
                ScalarRoutines=ScalarRelations(schemas,typeNamespace,collation),PreserveDuplicateRows=options.PreserveDuplicateRows,
                UseNamespaceReaders=options.Translator is SqlServerViewTranslator,UseClrResultTypes=managedImport
            });
            var translated=new HashSet<string>(result.Translated.Select(static target=>Key(target.Schema,target.View.Name)),StringComparer.OrdinalIgnoreCase);
            var blocked=new List<(ViewTranslationTarget Target,string Dependency)>();
            foreach(var target in result.Translated){
                foreach(var dependency in target.View.Dependencies??[]){
                    if(viewsByKey.ContainsKey(dependency)&&!translated.Contains(dependency)){
                        blocked.Add((target,dependency));
                        break;
                    }
                }
            }
            if(blocked.Count==0){
                issues.AddRange(result.Issues);
                var bindings=result.Translated.Select(target=>{
                    var schema=schemas.Single(schema=>string.Equals(schema.Source.Name,target.Schema,StringComparison.Ordinal));
                    var view=schema.Views.Single(view=>ReferenceEquals(view.Source,target.View));
                    var declaringType=options.Translator is SqlServerViewTranslator
                        ?$"{typeNamespace}.Extensions.{FileName(schema.Name)}"
                        :$"{typeNamespace}.Queries.{FileName(schema.Name)}Views";
                    return new GeneratedViewBinding(target.Schema,target.View.Name,FileName(schema.Name),declaringType,FileName(view.Name));
                }).ToArray();
                return new(result.Source,issues,bindings);
            }
            foreach(var (target,dependency) in blocked){
                issues.Add(new(CompatibilityObjectKind.View,target.Schema,target.View.Name,null,"DEPENDENCY",
                    $"使っているビュー '{dependency}' を取り込めないため、このビューも取り込めない。",
                    [
                        new("FixDependency",$"'{dependency}' の回避策を選ぶと、このビューも訳せるようになる。"),
                    ]));
                candidates.Remove(target);
            }
        }
    }

    private static ViewTranslationRelation Relation(SchemaName schema,string sourceName,string name,string rowType,IReadOnlyList<ColumnName> columns,bool isView,bool managedImport=false)=>
        new(schema.Source.Name,sourceName,$"Database.{schema.Name}.{name}",rowType,
            columns.Where(static column=>!column.Source.IsSynthetic).Select(column=>new ViewTranslationColumn(column.Source.Name,column.Name,
                isView&&managedImport&&column.Source.Type.SqlTypeName=="xml"?column.Source.Type with{RuntimeType=typeof(SqlXmlValue)}:column.Source.Type)).ToArray(),isView);

    private static CatalogRelation[] RoutineTableRelations(IReadOnlyList<SchemaName> schemas,string typeNamespace)=>
        schemas.SelectMany(schema=>schema.Tables.Where(static table=>table.Columns.All(static column=>column.Source.IsSynthetic||column.Source.Type.SqlTypeName is not null)).Select(table=>
            SqlServerViewTranslator.Relation(Relation(schema,table.Source.Name,table.Name,
                $"global::{typeNamespace}.Tables.{schema.Name}.{table.Name}",table.Columns,false)) with{
                    HasSystemVersioning=table.Source.TemporalPeriod is{HistoryTable:not null},HasTriggers=table.Source.Triggers.Any()
                })).ToArray();

    private static CatalogScalarRoutine[] ScalarRelations(IReadOnlyList<SchemaName> schemas,string typeNamespace,string collation, bool staticOnly=false)=>
        schemas.SelectMany(schema=>schema.Routines.Where(static routine=>routine.Source.Kind==RoutineKind.ScalarFunction
            &&routine.Source.ReturnType is not null&&!routine.Source.HasMutation&&routine.Source.Parameters.All(static parameter=>
                !parameter.IsOutput&&!parameter.IsTableValued&&parameter.Type.Kind!=DatabaseTypeKind.Date&&parameter.Type.RuntimeType!=typeof(SqlServer.Types.Bit))
            &&(routine.ReaderBody is not null||HasRoutineImplementation(routine.Source)))
            .Where(routine=>!staticOnly||routine.StaticScalar is not null).Select(routine=>new CatalogScalarRoutine(
                schema.Source.Name,routine.Source.Name,routine.StaticScalar is{} scalar
                    ?$"global::{typeNamespace}.Extensions.{schema.Name}.{scalar.Name}"
                    :$"q.Database.{schema.Name}.{routine.Name}",
                routine.Source.Parameters.OrderBy(static parameter=>parameter.Ordinal)
                    .Select(parameter=>SqlServerRoutineCompiler.ExpressionType(parameter.Type,collation)).ToArray(),
                SqlServerRoutineCompiler.ExpressionType(routine.Source.ReturnType!,collation)))).ToArray();

    private static void TranslateReaderRoutines(DatabaseCatalog catalog,IReadOnlyList<SchemaName> schemas,string typeNamespace,string databaseName){
        if(catalog.DefaultCollation is not{} collation){return;}
        var relations=RoutineTableRelations(schemas,typeNamespace);
        int previous;
        do{
            previous=ScalarRelations(schemas,typeNamespace,collation).Length;
            foreach(var schema in schemas){
                var translation=new TranslationCatalog(typeNamespace,$"global::{typeNamespace}.{databaseName}",collation,relations){
                    DefaultSchema=schema.Source.Name,ScalarRoutines=ScalarRelations(schemas,typeNamespace,collation)
                };
                foreach(var routine in schema.Routines){
                    var diagram=SqlServerDiagramObjectFlags.IsDiagramFunction(schema.Source.Name,routine.Source.Name);
                    if(routine.Source.Definition is null||routine.ReaderBody is not null||!diagram&&HasRoutineImplementation(routine.Source)){continue;}
                    string? body,diagnostic;
                    switch(routine.Source.Kind){
                        case RoutineKind.ScalarFunction when !routine.Source.HasMutation:
                            _=SqlServerRoutineCompiler.TryCompileWithReader(routine.Source,translation,out body,out diagnostic,out var owner);
                            routine.OwnerRestore=owner;
                            break;
                        case RoutineKind.TableFunction:
                            var rowType=$"global::{typeNamespace}.{RoutineRowQualifier(routine)}.{routine.TypeName}";
                            (body,diagnostic)=TranslateTableFunction(routine,translation,rowType);
                            break;
                        default:
                            continue;
                    }
                    routine.ReaderBody=body;
                    if(body is null){routine.ReaderDiagnostic=diagnostic;}
                }
            }
        }while(ScalarRelations(schemas,typeNamespace,collation).Length>previous);
    }

    private static void TranslateStaticScalars(IReadOnlyList<SchemaName> schemas,string typeNamespace,string databaseName,string collation){
        var candidates=new List<(SchemaName Schema,RoutineName Routine,string Name)>();
        foreach(var schema in schemas){
            var names=new CSharpIdentifierScope();
            names.Reserve(schema.Name);
            foreach(var view in schema.Views){names.Reserve(view.Name);}
            foreach(var routine in schema.Routines){names.Reserve(routine.Name);}
            foreach(var routine in schema.Routines){
                if(routine.Source.Kind==RoutineKind.ScalarFunction&&!routine.OwnerRestore&&
                    !SqlServerDiagramObjectFlags.IsDiagramFunction(schema.Source.Name,routine.Source.Name)&&
                    (routine.ReaderBody is not null||HasRoutineImplementation(routine.Source))&&
                    SqlServerRoutineCompiler.NativeSnapshotLanguage(routine.Source) is null){
                    candidates.Add((schema,routine,names.Get("__ImportedScalar_"+FileName(routine.Name))));
                }
            }
        }
        bool changed;
        do{
            changed=false;
            var known=ScalarRelations(schemas,typeNamespace,collation,staticOnly:true);
            foreach(var (schema,routine,name) in candidates){
                if(routine.StaticScalar is not null){continue;}
                var translation=new TranslationCatalog(typeNamespace,$"global::{typeNamespace}.{databaseName}",collation,[]){
                    DefaultSchema=schema.Source.Name,ScalarRoutines=known
                };
                // 表を解決できない目録で訳せた本体だけを候補とする。関数の参照先も確認済みの本体に限る。
                if(!SqlServerRoutineCompiler.TryCompileWithReader(routine.Source,translation,out var body,out _,out var owner)){
                    SqlServerRoutineCompiler.TryCompile(routine.Source,collation,out var implementation,out _);
                    body=implementation?.CSharpBody;
                }
                if(body is null||owner||!IsStaticScalarBody(body)){continue;}
                routine.StaticScalar=new(name,body);
                changed=true;
            }
        }while(changed);

        static bool IsStaticScalarBody(string body){
            var block=CSharpSyntaxFactory.ParseStatement("{"+body+"}");
            return !block.ContainsDiagnostics&&!block.DescendantNodes().OfType<CSharpIdentifierName>().Any(static name=>
                name.Identifier.ValueText is "q" or "SecurityFunctions" or "ForCurrentStatement" or
                    "GetDate" or "GetUtcDate" or "SysDateTime" or "SysUtcDateTime" or "SysDateTimeOffset");
        }
    }

    private static void InlineUnreferencedScalarBodies(IReadOnlyList<SchemaName> schemas,string typeNamespace,IReadOnlyList<GeneratedSourceFile> files){
        const string helperPrefix="__ImportedScalar_";
        var candidates=schemas.SelectMany(schema=>schema.Routines.Where(static routine=>routine.StaticScalar is not null)
            .Select(routine=>(Schema:schema.Name,Routine:routine,Scalar:routine.StaticScalar!))).ToArray();
        if(candidates.Length==0){return;}
        // ビューや getter などの生成済みの式と、他の関数本体から参照される静的な入口を残す。
        var references=files.Select(static file=>file.Content).Concat(candidates.Select(static item=>"{"+item.Scalar.Body+"}"))
            .Where(source=>source.Contains(helperPrefix,StringComparison.Ordinal))
            .SelectMany(static source=>CSharpSyntaxFactory.ParseCompilationUnit(source).DescendantNodes().OfType<CSharpMemberAccess>())
            .Where(access=>access.Name.Identifier.ValueText.StartsWith(helperPrefix,StringComparison.Ordinal))
            .Select(static access=>(Owner:access.Expression.ToString(),Name:access.Name.Identifier.ValueText))
            .ToHashSet();
        foreach(var (schema,routine,scalar) in candidates){
            if(!references.Contains(($"global::{typeNamespace}.Extensions.{schema}",scalar.Name))){
                routine.StaticScalar=scalar with{DeclareSeparately=false};
            }
        }
    }

    private static (string? Body,string? Diagnostic) TranslateTableFunction(RoutineName routine,TranslationCatalog catalog,string rowType){
        var definition=routine.Source;
        using var reader=new StringReader(definition.Definition!);
        var parsed=new TSql180Parser(true).Parse(reader,out var errors);
        if(errors.Count!=0){return(null,errors[0].Message);}
        if(parsed is not TSqlScript{Batches:[{Statements:[FunctionStatementBody{MethodSpecifier:null} function]}]}
            ||routine.Columns.Count==0||function.Parameters.Count!=definition.Parameters.Count
            ||function.Name.BaseIdentifier.Value!=definition.Name
            ||(function.Name.SchemaIdentifier?.Value??"dbo")!=definition.SchemaName){
            return(null,"テーブル値関数の SQL 定義と目録が一致しません。");
        }
        var parameters=definition.Parameters.OrderBy(parameter=>parameter.Ordinal).ToArray();
        var names=RoutineParameterNames(definition,hasReceiver:true);
        const string outputRow="__seamlessFunctionRow";
        if(names.Values.Contains(outputRow,StringComparer.Ordinal)){return(null,"引数名が結果表の変数名と重なっています。");}
        var generatedNames=new HashSet<string>(names.Values.Select(FileName),StringComparer.Ordinal);
        string Allocate(string prefix){
            var name=prefix;
            for(var suffix=2;!generatedNames.Add(name);suffix++){name=prefix+suffix;}
            return name;
        }
        var sequence=Allocate("__seamlessFunctionRows");
        var projectedRow=Allocate("__seamlessProjectedRow");
        string AsSet(string rows)=>$"return global::Seamless.Database.SqlServer.Functions.SqlProjection.ProjectRows({rows},static {projectedRow}=>{projectedRow});";
        var variables=new Dictionary<string,BoundExpression>(StringComparer.Ordinal);
        try{
            for(var index=0;index<parameters.Length;index++){
                var parameter=parameters[index];
                if(parameter.IsOutput||parameter.IsTableValued||!string.Equals(parameter.Name,function.Parameters[index].VariableName.Value,StringComparison.Ordinal)){
                    return(null,"テーブル値関数の引数メタデータが定義と一致しません。");
                }
                var type=SqlServerRoutineCompiler.ExpressionType(parameter.Type,catalog.DatabaseCollation);
                var name=names[parameter.Name];
                var value=type.Name=="date"?$"global::Seamless.Database.SqlServer.Functions.SqlTemporal.FromDateOnly({name})":$"({SqlTypeRules.ClrType(type)}){name}";
                variables.Add(parameter.Name,new BoundLiteral(value,type));
            }
            var binder=new SqlBinder(catalog,variables:variables,useDefaultSession:false,useDefaultCalendarSettings:true,useAuthenticatedRoutineSession:true);
            var emitter=new CSharpEmitter(tableRoutine:true){TextRules=catalog.TextRules};
            var columns=routine.Columns.Select(column=>column.Source.Type).ToArray();
            var types=columns.Select(column=>SqlServerRoutineCompiler.ExpressionType(column,catalog.DatabaseCollation)).ToArray();
            if(function.ReturnType is SelectFunctionReturnType{SelectStatement:{
                WithCtesAndXmlNamespaces:null,Into:null,OptimizerHints.Count:0,QueryExpression:var inlineQuery}}){
                if(function.Options.Any(option=>option.OptionKind is not (FunctionOptionKind.SchemaBinding or FunctionOptionKind.NativeCompilation))){
                    return(null,"インラインテーブル値関数のオプションが未対応です。");
                }
                var schemaBinding=function.Options.Any(static option=>option.OptionKind==FunctionOptionKind.SchemaBinding);
                var native=function.Options.Any(static option=>option.OptionKind==FunctionOptionKind.NativeCompilation);
                if(native&&!schemaBinding){return(null,"ネイティブ関数には SCHEMABINDING が必要です。");}
                var inlineBody=ResultRows(inlineQuery,requireColumnNames:true,asSet:true);
                if(binder.Warnings.Count==0&&function.Parameters.All(static parameter=>parameter.Value is null)){
                    routine.InlineTableFunctionSchemaBinding=schemaBinding;
                    routine.NativeTableFunction=native;
                }
                return binder.Warnings.Count>0?(null,binder.Warnings[0].Message):(inlineBody,null);
            }
            if(function is not{Options.Count:0,ReturnType:TableValuedFunctionReturnType{DeclareTableVariableBody:
                {VariableName.Value:var target,Definition:{TableConstraints.Count:0,Indexes.Count:0,SystemTimePeriod:null,ColumnDefinitions:var declarations}}},
                StatementList:{} statements}||declarations.Count!=routine.Columns.Count){
                return(null,"単一 SELECT または単純な戻り表を持つテーブル値関数の定義が必要です。");
            }
            for(var index=0;index<declarations.Count;index++){
                var column=declarations[index];
                if(column.ColumnIdentifier.Value!=routine.Columns[index].Source.Name||column.Constraints.Any(constraint=>constraint is not NullableConstraintDefinition)
                    ||column.DefaultConstraint is not null||column.ComputedColumnExpression is not null||column.IdentityOptions is not null
                    ||column.Index is not null||column.IsRowGuidCol||column.StorageOptions is not null||column.Collation is not null){
                    return(null,"戻り表に未対応の列定義または制約があります。");
                }
            }
            for(var index=0;index<columns.Length;index++){
                if(columns[index] is{Kind:DatabaseTypeKind.String,RuntimeType:null,SqlTypeName:"nvarchar",MaximumLength:>0 and <=4000 and var width} text){
                    columns[index]=text with{TextBufferType=$"global::{catalog.RootNamespace}.TextWidths.TextBuffer{width}"};
                }
            }
            var body=new StringBuilder();
            var statementList=statements.Statements;
            while(statementList is [BeginEndBlockStatement{StatementList:{} nested}]){statementList=nested.Statements;}
            if(statementList.Count==0||statementList[^1] is not ReturnStatement{Expression:null}){
                return(null,"テーブル値関数の最後に RETURN が必要です。");
            }
            foreach(var statement in statementList.Take(statementList.Count-1)){Append(statement);}
            if(binder.Warnings.Count>0){return(null,binder.Warnings[0].Message);}
            routine.Columns=routine.Columns.Select((column,index)=>column with{Source=column.Source with{Type=columns[index]}}).ToArray();
            routine.HasMultiStatementTableBody=function.Parameters.All(static parameter=>parameter.Value is null);
            return($"{AsSet(sequence+"()")}global::System.Collections.Generic.IEnumerable<{rowType}> {sequence}(){{{body}yield break;}}",null);

            string ResultRows(QueryExpression query,bool requireColumnNames,bool asSet=false){
                if(binder.BindQuery(query,null) is not BoundSelect{Distinct:false} select){
                    throw SqlBinder.Unsupported(query,"SQLT116","テーブル値関数の集合演算または DISTINCT");
                }
                if(select.Items.Count!=types.Length){throw SqlBinder.Unsupported(query,"SQLT116","テーブル値関数の結果列数");}
                for(var index=0;index<types.Length;index++){
                    var item=select.SelectItems[index];
                    if(requireColumnNames&&item.Name!=routine.Columns[index].Source.Name){
                        throw SqlBinder.Unsupported(query,"SQLT116","テーブル値関数の結果列名と目録が一致しません");
                    }
                    select.SelectItems[index]=item with{Expression=binder.Convert(item.Expression,types[index],query,explicitConversion:true)};
                }
                if(asSet&&select is {From:BoundUnitFrom,Where:null,GroupBy.Count:0,Having:null,HasAggregates:false}
                    &&columns.All(static column=>column is {Kind:DatabaseTypeKind.Int32,IsNullable:false,RuntimeType:null})){
                    var values=select.Items.Select(static item=>IntegerConstant(item.Expression)).ToArray();
                    if(values.All(static value=>value is not null)){
                        return $"return global::Seamless.Linq.Set.Of(new {rowType}({string.Join(",",values)}));";
                    }
                }
                var rows=emitter.TableRoutineRows(select,rowType,columns);
                return asSet?AsSet(rows):rows;
            }

            static string? IntegerConstant(BoundExpression value){
                // SQL Server の目録が持つ int の格納幅は、式の int リテラルには付かない。値は同じ int のまま。
                if(value is BoundConvert{Target.Name:"int",Operand:{Type.Name:"int"} operand}){value=operand;}
                return value is BoundLiteral{LiteralType.Name:"int",Code:var code}&&code.StartsWith("(int?)",StringComparison.Ordinal)
                    &&int.TryParse(code.AsSpan(6),global::System.Globalization.NumberStyles.AllowLeadingSign,global::System.Globalization.CultureInfo.InvariantCulture,out _)
                    ?code[6..]:null;
            }

            void Append(TSqlStatement statement){
                switch(statement){
                    case BeginEndBlockStatement block:
                        foreach(var child in block.StatementList.Statements){Append(child);}
                        break;
                    case IfStatement conditional:
                        var test=binder.BindBoolean(conditional.Predicate,new BoundScope(null),aggregateAllowed:false);
                        body.Append($"if({emitter.ConditionResult(test)}){{");
                        Append(conditional.ThenStatement);
                        body.Append('}');
                        if(conditional.ElseStatement is{} otherwise){
                            body.Append("else{");
                            Append(otherwise);
                            body.Append('}');
                        }
                        break;
                    case InsertStatement{WithCtesAndXmlNamespaces:null,OptimizerHints.Count:0,InsertSpecification:{
                        Target:VariableTableReference{Variable.Name:var name},Columns.Count:0,TopRowFilter:null,OutputClause:null,OutputIntoClause:null,
                        InsertSource:SelectInsertSource{Select:QuerySpecification{UniqueRowFilter:not UniqueRowFilter.Distinct,WindowClause:null} query}}}
                        when string.Equals(name,target,StringComparison.Ordinal):
                        body.Append($"foreach(var {outputRow} in {ResultRows(query,requireColumnNames:false)}){{yield return {outputRow};}}");
                        break;
                    default:
                        throw SqlBinder.Unsupported(statement,"SQLT116",$"テーブル値関数の {statement.GetType().Name}");
                }
            }
        }catch(Exception error) when(error is TranslationUnsupportedException or FormatException or OverflowException or InvalidOperationException or ArgumentException){
            return(null,error.Message);
        }
    }

    private static Dictionary<(string Schema,string Name),GeneratedRoutineBinding> TranslateProcedures(
        DatabaseCatalog catalog,IReadOnlyList<SchemaName> schemas,string typeNamespace,string databaseName,
        IReadOnlyList<GeneratedViewBinding> translatedViews,List<string> sqlSignatures,
        HashSet<(string Schema,string Name)> omittedProcedures,List<CompatibilityIssue> compatibility,bool managedImport,out GeneratedSourceFile? file){
        HashSet<(string,string)>? observed=null;
        var result=new Dictionary<(string,string),GeneratedRoutineBinding>();
        file=null;
        if(catalog.DefaultCollation is not{} collation||!schemas.Any(static schema=>schema.Routines.Any(static routine=>
            routine.Source is{Kind:RoutineKind.StoredProcedure,Definition:not null,CreatedBySchemaPublisher:false}))){return result;}
        const string path="Procedures/Procedures.cs";
        var emitted=translatedViews.Select(view=>(view.SourceSchema,view.SourceName)).ToHashSet();
        var relations=RoutineTableRelations(schemas,typeNamespace).Concat(schemas.SelectMany(schema=>schema.Views
            .Where(view=>emitted.Contains((schema.Source.Name,view.Source.Name)))
            .Select(view=>SqlServerViewTranslator.Relation(Relation(schema,view.Source.Name,view.Name,
                $"global::{typeNamespace}.Views.{FileName(schema.Name)}.{FileName(view.Name)}",view.Columns,true,managedImport))))).ToArray();
        var source=Header().AppendLine("using global::Seamless.Linq;");
        var viewNamespaces=translatedViews.Select(static view=>view.DeclaringTypeName[..view.DeclaringTypeName.LastIndexOf('.')])
            .Distinct(StringComparer.Ordinal);
        foreach(var viewNamespace in viewNamespaces){source.AppendLine($"using global::{viewNamespace};");}
        source.AppendLine($"namespace {typeNamespace}.Procedures;");
        foreach(var schema in schemas){
            var translation=new TranslationCatalog(typeNamespace,$"global::{typeNamespace}.{databaseName}",collation,relations){DefaultSchema=schema.Source.Name};
            var className=schema.Name;
            source.AppendLine($"public static partial class {className}{{");
            foreach(var routine in schema.Routines){
                var salesOrder=SqlServerTransactionalProcedure.IsSalesOrderInsert(schema.Source.Name,routine.Source.Name);
                var diagram=SqlServerTransactionalProcedure.IsDiagramProcedure(schema.Source.Name,routine.Source.Name);
                if(routine.Source is not{Kind:RoutineKind.StoredProcedure,Definition:not null,CreatedBySchemaPublisher:false}
                    ||routine.Source.Parameters.Any(p=>p.IsTableValued
                        ?!(salesOrder&&p.Name=="@SalesOrderDetails"
                            ||SqlServerTransactionalProcedure.WebsiteTableParameterSqlType(schema.Source.Name,routine.Source.Name,p.Name) is not null)
                        :p.Type.SqlTypeName is null)){
                    continue;
                }
                // 専用の読み取りは、XML や smallmoney のような専用の C# の型を持つ引数を扱わない。
                if(routine.Source.Parameters.Any(static p=>!p.IsTableValued&&p.Type.RuntimeType is{} type&&type!=typeof(SqlServer.Types.Bit))){
                    ConvertStatements();
                    continue;
                }
                var names=RoutineParameterNames(routine.Source,hasReceiver:true);
                var parameters=routine.Source.Parameters.OrderBy(static p=>p.Ordinal).Select(p=>p.IsOutput
                    ?$"ref {TypeName(p.Type with{IsNullable=true})} {names[p.Name]}"
                    :$"{TypeName(p.Type)} {names[p.Name]}").ToArray();
                var mutation=routine.Source.HasMutation;
                var readReceiver=$"global::{typeNamespace}.{schema.Name}.IReader";
                var receiver=mutation?$"{translation.ContainerType}.I{FileName(schema.Name)}Transaction":readReceiver;
                var prefix=new List<string>{"this "+receiver+" q"};
                string returnType;
                string body;
                var exportableSignature=false;
                var suppressResultRowCount=false;
                var hasOptionalInputs=false;
                var options=SqlServerProcedureOptions.None;
                int? outputDefault=null;
                var positionalDefaults=new List<string>();
                if(SqlServerTransactionalProcedure.ReadDelivery(routine.Source) is{} delivery){
                    returnType="int";
                    prefix.Add("global::Seamless.Database.ISqlProcedureWriteControl sqlOutput");
                    body=SqlServerTransactionalProcedure.DeliveryBody(translation.ContainerType["global::".Length..],typeNamespace,delivery);
                    exportableSignature=true;
                }else if(routine.Source.Parameters.All(static parameter=>parameter.Type.RuntimeType is null)
                    &&TryTranslateScalarProcedure(routine,translation,names,out body,out var printOnly,out outputDefault)){
                    returnType="int";
                    var writes=mutation&&!printOnly;
                    if(!writes&&mutation){prefix[0]=$"this {readReceiver} q";}
                    var interfaceName=writes?"ISqlProcedureWriteControl":"ISqlProcedureControl";
                    prefix.Add("global::Seamless.Database."+interfaceName+" sqlOutput");
                }else if((salesOrder||!routine.Source.Parameters.Any(static parameter=>parameter.IsOutput))
                    &&TryTranslateProcedure(routine,translation,schema.Source.Routines,out body,out var defaults,out options,out var sqlServerRestoreOnly)){
                    if(sqlServerRestoreOnly){
                        ConvertStatements();
                        continue;
                    }
                    returnType="global::Seamless.Database.ResultSet";
                    suppressResultRowCount=options==SqlServerProcedureOptions.NoCount;
                    if(suppressResultRowCount){options=SqlServerProcedureOptions.None;}
                    if(mutation){prefix[0]=$"this {readReceiver} q";}
                    if(SqlServerTransactionalProcedure.IsFullTextSearch(schema.Source.Name,routine.Source.Name)){
                        parameters[1]="bool? "+names["@useInflectional"];
                        parameters[2]="bool? "+names["@useThesaurus"];
                    }
                    var firstDefault=Array.FindIndex(defaults,static value=>value is not null);
                    hasOptionalInputs=firstDefault>=0;
                    exportableSignature=firstDefault<0||defaults.Skip(firstDefault).All(static value=>value is {Length:>0});
                    if((salesOrder||diagram||SqlServerTransactionalProcedure.IsShipInfoWrapper(schema.Source.Name,routine.Source.Name))
                        &&defaults.All(static value=>value is null or {Length:>0})){
                        for(var index=0;index<parameters.Length;index++){
                            if(defaults[index] is{} value){
                                positionalDefaults.Add($"new({index},{value})");
                            }
                        }
                        exportableSignature=true;
                    }else if(exportableSignature){
                        for(var index=0;index<parameters.Length;index++){
                            if(defaults[index] is{} value){parameters[index]+="="+value;}
                        }
                    }
                }else{
                    ConvertStatements();
                    continue;
                }
                var signature=string.Join(",",prefix.Concat(parameters));
                var method=$"public static {returnType} {routine.Name}({signature}){body}";
                if(exportableSignature){
                    var ordered=routine.Source.Parameters.OrderBy(static p=>p.Ordinal).ToArray();
                    var sysnames=DeclaredSysnameParameters(routine.Source.Definition!);
                    var parameterTypes=salesOrder?SqlServerTransactionalProcedure.SalesOrderSqlTypes(routine.Source.Name=="usp_InsertSalesOrder_inmem")
                        :diagram?SqlServerTransactionalProcedure.DiagramSqlTypes(routine.Source.Name)
                        :ordered.Select(p=>p.IsTableValued?SqlServerTransactionalProcedure.WebsiteTableParameterSqlType(schema.Source.Name,routine.Source.Name,p.Name)!
                            :sysnames.Contains(p.Name)?"sysname":SqlServer.SqlServerSchemaScript.TypeText(p.Type)).ToArray();
                    var settings=new List<string>();
                    if(options!=SqlServerProcedureOptions.None){settings.Add($"ProcedureOptions=(global::Seamless.Database.SqlServerProcedureOptions){(int)options}");}
                    if(positionalDefaults.Count>0){settings.Add($"ParameterDefaults=[{string.Join(",",positionalDefaults)}]");}
                    if(!suppressResultRowCount||hasOptionalInputs||settings.Count!=0||!ordered.Select((p,index)=>
                        p.Name=="@"+names[p.Name].TrimStart('@')&&MatchesInferredRoutineSqlType(p.Type,managedImport,parameterTypes[index])).All(match=>match)){
                        var types=string.Join(",",parameterTypes.Select(RoutineTypeSource));
                        var originalNames=string.Join(",",ordered.Select(p=>Literal(p.Name)));
                        sqlSignatures.Add(SqlSignature(routine.Source,types,originalNames,string.Join(",",settings)));
                    }
                }
                // [名前] 手続きの名前はメソッド名、スキーマは受け手(<スキーマ>.IReader または I<スキーマ>Transaction)。SQL の名前が違うときだけ SqlName で持つ。
                source.AppendLine("[global::Seamless.Database.Procedure]");
                if(SqlNameAttribute(routine.Name,routine.Source.Name) is{Length:>0} procedureName){source.AppendLine(procedureName);}
                source.AppendLine(method);
                if(outputDefault is{} defaultValue){
                    var name=names[routine.Source.Parameters[0].Name];
                    var byValue=$"int? {name}={defaultValue.ToString(global::System.Globalization.CultureInfo.InvariantCulture)}";
                    source.AppendLine($"internal static int {routine.Name}({string.Join(",",prefix)},{byValue})=>{routine.Name}(q,sqlOutput,ref {name});");
                }
                result.Add((schema.Source.Name,routine.Source.Name),new(catalog.Name,schema.Source.Name,routine.Source.Name,
                    RoutineKind.StoredProcedure,$"{typeNamespace}.Procedures.{FileName(className)}",FileName(routine.Name),path,method,false));

                void ConvertStatements(){
                    if(AddStatementProcedure(schema,routine,translation,className,source,result,out var reason)){return;}
                    omittedProcedures.Add((schema.Source.Name,routine.Source.Name));
                    compatibility.Add(new(CompatibilityObjectKind.StoredProcedure,schema.Source.Name,routine.Source.Name,null,
                        "ROUTINE_SQL_SERVER_RESTORE",OmittedProcedureReason(routine.Source.Definition!,reason),
                        [new("ManualCSharp","必要なら、同じ動きを C# の操作として Schema に書く。")]));
                }
            }
            source.AppendLine("}");
        }
        if(result.Count>0){file=new(path,source.ToString());}
        foreach(var routine in schemas.SelectMany(static schema=>schema.Routines).Where(routine=>result.ContainsKey((routine.Source.SchemaName,routine.Source.Name)))){
            compatibility.AddRange(ProcedureDifferenceIssues(routine.Source));
        }
        return result;

        // 文を1つずつ訳す共通の変換。元の SQL も型の記録も付けない。
        bool AddStatementProcedure(SchemaName schema,RoutineName routine,TranslationCatalog translation,string className,StringBuilder source,
            Dictionary<(string,string),GeneratedRoutineBinding> result,out string reason){
            var names=RoutineParameterNames(routine.Source,hasReceiver:true);
            if(ProcedureTranslator.Translate(routine.Source,translation,names,
                (observed??=ProcedureTranslator.ObservedProcedures(catalog)).Contains((schema.Source.Name.ToUpperInvariant(),routine.Source.Name.ToUpperInvariant())),out reason) is not{} translated){return false;}
            var signature=$"this global::{typeNamespace}.{schema.Name}.IReader q,global::Seamless.Database.IProcedureExecution sql";
            if(translated.Parameters.Length>0){signature+=","+translated.Parameters;}
            var method=$"public static int {routine.Name}({signature}){translated.Body}";
            source.AppendLine("[global::Seamless.Database.Procedure]");
            if(SqlNameAttribute(routine.Name,routine.Source.Name) is{Length:>0} procedureName){source.AppendLine(procedureName);}
            source.AppendLine(method);
            result.Add((schema.Source.Name,routine.Source.Name),new(catalog.Name,schema.Source.Name,routine.Source.Name,
                RoutineKind.StoredProcedure,$"{typeNamespace}.Procedures.{FileName(className)}",FileName(routine.Name),path,method,false){OwnerRestore=translated.RunsAsOwner});
            return true;
        }
    }

    // 変換できた手続きのうち、SQL Server と動きが変わるもの。取り込みは止めない。
    private static IEnumerable<CompatibilityIssue> ProcedureDifferenceIssues(RoutineCatalog routine){
        var differences=ProcedureTranslator.Differences(routine.Definition!);
        if(differences.StopsOnError){yield return Issue("PROCEDURE_STOPS_ON_ERROR","元の手続きは、エラーの後も次の文へ進みます。変換後は、エラーが起きた所で止まります。");}
        if(differences.FailsOnComputationError){yield return Issue("PROCEDURE_FAILS_ON_COMPUTATION_ERROR","元の手続きは、失敗した計算を NULL にして続けます。変換後は、エラーになります。");}
        if(differences.DroppedLockHints){yield return Issue("PROCEDURE_DROPPED_LOCK_HINTS","ロックの指定は、結果に影響しないため外しました。");}

        CompatibilityIssue Issue(string code,string difference)=>new(CompatibilityObjectKind.StoredProcedure,routine.SchemaName,routine.Name,null,code,difference,[]);
    }

    private static bool TryTranslateScalarProcedure(RoutineName routine,TranslationCatalog catalog,IReadOnlyDictionary<string,string> names,out string body,
        out bool printsOnly,out int? outputDefault){
        body="";
        printsOnly=false;
        outputDefault=null;
        if(names.Values.Any(name=>name.TrimStart('@')=="sqlOutput")){return false;}
        using var reader=new StringReader(routine.Source.Definition!);
        var script=new TSql180Parser(true).Parse(reader,out var errors);
        if(errors.Count!=0||script is not TSqlScript{Batches:[{Statements:[ProcedureStatementBody{
            Options.Count:0,IsForReplication:false,ProcedureReference.Number:null,MethodSpecifier:null,StatementList:{} statements
        } procedure]}]}||procedure.Parameters.Count!=routine.Source.Parameters.Count){
            return false;
        }
        var declared=routine.Source.Parameters.OrderBy(static parameter=>parameter.Ordinal).ToArray();
        for(var i=0;i<declared.Length;i++){
            var parameter=declared[i];
            if(procedure.Parameters[i].Modifier!=(parameter.IsOutput?ParameterModifier.Output:ParameterModifier.None)
                ||!procedure.Parameters[i].VariableName.Value.Equals(parameter.Name,StringComparison.Ordinal)
                ||procedure.Parameters[i].Value is not(null or NullLiteral or StringLiteral or IntegerLiteral or NumericLiteral or RealLiteral or BinaryLiteral)
                ||parameter.IsOutput&&parameter.Type.Kind is not(DatabaseTypeKind.Int32 or DatabaseTypeKind.Int64 or DatabaseTypeKind.Int16 or DatabaseTypeKind.Byte)){
                return false;
            }
        }
        while(statements.Statements is [BeginEndBlockStatement{StatementList:{} nested}]){statements=nested;}
        if(SqlServerProcedureSequence.Read(routine.Source,statements.Statements) is not null){return false;}
        var variables=new Dictionary<string,BoundExpression>(StringComparer.Ordinal);
        foreach(var parameter in routine.Source.Parameters){
            var type=SqlServerRoutineCompiler.ExpressionType(parameter.Type,catalog.DatabaseCollation);
            if(type.Name=="date"){return false;}
            variables.Add(parameter.Name,new BoundLiteral($"({SqlTypeRules.ClrType(type)}){names[parameter.Name]}",type));
        }
        var functions=new Dictionary<string,BoundExpression>(StringComparer.Ordinal){
            ["ERROR_NUMBER"]=new BoundLiteral("sqlOutput.Error?.Number",SqlTypeRules.Int),
            ["ERROR_SEVERITY"]=new BoundLiteral("sqlOutput.Error?.Severity",SqlTypeRules.Int),
            ["ERROR_STATE"]=new BoundLiteral("sqlOutput.Error?.State",SqlTypeRules.Int),
            ["ERROR_LINE"]=new BoundLiteral("sqlOutput.Error?.Line",SqlTypeRules.Int),
            ["ERROR_PROCEDURE"]=new BoundLiteral("sqlOutput.Error?.Procedure",SqlTypeRules.NVarChar(128,catalog.DatabaseCollation)),
            ["ERROR_MESSAGE"]=new BoundLiteral("sqlOutput.Error?.Message",SqlTypeRules.NVarChar(4000,catalog.DatabaseCollation)),
            ["XACT_STATE"]=new BoundLiteral("(short?)sqlOutput.TransactionState",new("smallint")),
            ["USER_NAME"]=new BoundLiteral("sqlOutput.CurrentUser",SqlTypeRules.NVarChar(128,catalog.DatabaseCollation))
        };
        try{
            var binder=new SqlBinder(catalog,variables:variables,useDefaultSession:false,procedureFunctions:functions);
            var emitter=new CSharpEmitter(){TextRules=catalog.TextRules};
            var scope=new BoundScope(null);
            var emitted=new StringBuilder("{");
            var noCount=statements.Statements.FirstOrDefault() is PredicateSetStatement{Options:SetOptions.NoCount,IsOn:true};
            if(noCount){emitted.Append("sqlOutput.SuppressRowCountNotification();");}
            var commands=statements.Statements.Skip(noCount?1:0).ToArray();
            // 転送用目録の HasMutation は保守的な値なので、PRINT だけの場合は構文で確認する。
            printsOnly=declared.Length==0&&commands.Length>0&&commands.All(static statement=>statement is PrintStatement);
            if(routine.Source.HasMutation&&!noCount&&!printsOnly){return false;}
            var hasInsert=false;
            var identifiers=names.Values.Select(static name=>name.TrimStart('@')).ToHashSet(StringComparer.Ordinal);
            var nextLocal=0;
            var terminated=false;
            foreach(var statement in commands){
                if(terminated||!Emit(statement,0,null,out terminated)){return false;}
            }
            if(binder.Warnings.Count!=0||!printsOnly&&routine.Source.HasMutation!=hasInsert){return false;}
            if(!terminated){emitted.Append("return 0;");}
            body=emitted.Append('}').ToString();
            if(hasInsert&&noCount&&declared is [{IsOutput:true,Type.Kind:DatabaseTypeKind.Int32}]
                &&procedure.Parameters[0].Value is IntegerLiteral literal&&int.TryParse(literal.Value,
                    global::System.Globalization.NumberStyles.None,global::System.Globalization.CultureInfo.InvariantCulture,out var number)){
                outputDefault=number;
            }
            return true;

            string Local(){
                string identifier;
                do{identifier="__seamlessProcedure"+(++nextLocal).ToString(global::System.Globalization.CultureInfo.InvariantCulture);}
                while(!identifiers.Add(identifier));
                return identifier;
            }

            bool Emit(TSqlStatement statement,int depth,string? tryLine,out bool returns){
                returns=false;
                if(depth>=24){return false;}
                if(tryLine is not null){
                    // SQL Server の ERROR_LINE() は CREATE より前の空行やコメントも数える。
                    var line=statement.StartLine;
                    emitted.Append(tryLine).Append('=').Append(line.ToString(global::System.Globalization.CultureInfo.InvariantCulture)).Append(';');
                }
                switch(statement){
                    case BeginEndBlockStatement{StatementList:{} block}:
                        emitted.Append('{');
                        foreach(var child in block.Statements){
                            if(returns||!Emit(child,depth+1,tryLine,out returns)){return false;}
                        }
                        emitted.Append('}');
                        return true;
                    case IfStatement branch:
                        var condition=binder.BindBoolean(branch.Predicate,scope,aggregateAllowed:false);
                        emitted.Append("if(").Append(emitter.ConditionResult(condition)).Append("){");
                        if(!Emit(branch.ThenStatement,depth+1,tryLine,out var thenReturns)){return false;}
                        emitted.Append('}');
                        if(branch.ElseStatement is null){return true;}
                        emitted.Append("else{");
                        if(!Emit(branch.ElseStatement,depth+1,tryLine,out var elseReturns)){return false;}
                        emitted.Append('}');
                        returns=thenReturns&&elseReturns;
                        return true;
                    case SetVariableStatement{AssignmentKind:AssignmentKind.Equals,FunctionCallExists:false,Expression:{} expression,Variable.Name:var name}
                        when declared.Any(parameter=>parameter.IsOutput&&parameter.Name==name):
                        emitted.Append(names[name]).Append('=').Append(Convert(expression,variables[name].Type)).Append(';');
                        return true;
                    case ReturnStatement{Expression:null}:
                        emitted.Append("return 0;");
                        returns=true;
                        return true;
                    case ReturnStatement{Expression:IntegerLiteral or UnaryExpression{Expression:IntegerLiteral}} exit:
                        emitted.Append("return ").Append(Convert(exit.Expression!,SqlTypeRules.Int)).Append("??0;");
                        returns=true;
                        return true;
                    case PrintStatement print:
                        return EmitPrint(print);
                    case InsertStatement insert when routine.Source.HasMutation:
                        if(!EmitInsert(insert)){return false;}
                        hasInsert=true;
                        return true;
                    case TryCatchStatement protectedBlock when tryLine is null:
                        return EmitTry(protectedBlock,depth+1,out returns);
                    case ExecuteStatement{Options.Count:0,ExecuteSpecification:{
                        Variable:null,LinkedServer:null,ExecuteContext:null,
                        ExecutableEntity:ExecutableProcedureReference{AdHocDataSource:null,Parameters.Count:0,ProcedureReference:{
                            ProcedureVariable:null,ProcedureReference:{Number:null,Name.Identifiers:[var schema,var procedureName]}
                        }}}}:
                        emitted.Append("sqlOutput.Execute(").Append(CSharpNames.String(schema.Value)).Append(',')
                            .Append(CSharpNames.String(procedureName.Value)).Append(");");
                        return true;
                    default:
                        return false;
                }
            }

            bool EmitTry(TryCatchStatement block,int depth,out bool returns){
                returns=false;
                var line=Local();
                var error=Local();
                var scopeName=Local();
                emitted.Append("{int ").Append(line).Append("=1;try{using(sqlOutput.EnterTry()){");
                var tryReturns=false;
                foreach(var child in block.TryStatements.Statements){
                    if(tryReturns||!Emit(child,depth,line,out tryReturns)){return false;}
                }
                emitted.Append("}}catch(global::Seamless.Database.Query.SqlQueryException ").Append(error)
                    .Append(") when(").Append(error).Append(".Number is 245 or 515 or 547 or 2601 or 2627 or 8114 or 8115 or 8134){")
                    .Append("using var ").Append(scopeName).Append("=sqlOutput.EnterCatch(").Append(error).Append(',').Append(line).Append(");");
                var catchReturns=false;
                foreach(var child in block.CatchStatements.Statements){
                    if(catchReturns||!Emit(child,depth,null,out catchReturns)){return false;}
                }
                emitted.Append("}}");
                returns=tryReturns&&catchReturns;
                return true;
            }

            string Convert(ScalarExpression expression,SqlTypeDescriptor target){
                var value=expression is GlobalVariableExpression global&&routine.Source.HasMutation
                    &&global.Name.Equals("@@IDENTITY",StringComparison.OrdinalIgnoreCase)
                    ?new BoundLiteral("sqlOutput.LastIdentity",SqlTypeRules.Decimal(38,0))
                    :binder.BindScalar(expression,scope,aggregateAllowed:false);
                return emitter.ScalarResult(binder.Convert(value,target,expression,explicitConversion:true));
            }

            bool EmitInsert(InsertStatement insert){
                if(insert is not {WithCtesAndXmlNamespaces:null,OptimizerHints.Count:0,InsertSpecification:{
                    TopRowFilter:null,OutputClause:null,OutputIntoClause:null,
                    Target:NamedTableReference{Alias:null,TableHints.Count:0,SchemaObject:{
                        ServerIdentifier:null,DatabaseIdentifier:null,SchemaIdentifier.Value:var owner,BaseIdentifier.Value:var table}},
                    InsertSource:ValuesInsertSource{IsDefaultValues:false,RowValues:[var row]},Columns:var columns
                }}||columns.Count==0||columns.Count!=row.ColumnValues.Count||catalog.Find(owner,table) is not{} relation||relation.IsView){
                    return false;
                }
                var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var arguments=new List<string>();
                var columnNames=new List<string>();
                for(var i=0;i<columns.Count;i++){
                    if(columns[i].MultiPartIdentifier?.Identifiers is not [var name]||!names.Add(name.Value)
                        ||!relation.Columns.Any(column=>column.Name.Equals(name.Value,StringComparison.OrdinalIgnoreCase))){return false;}
                    var value=binder.BindScalar(row.ColumnValues[i],scope,aggregateAllowed:false);
                    columnNames.Add(CSharpNames.String(name.Value));
                    arguments.Add(emitter.ScalarResult(value));
                }
                emitted.Append("sqlOutput.Insert(").Append(CSharpNames.String(relation.Schema)).Append(',')
                    .Append(CSharpNames.String(relation.Name)).Append(",[").Append(string.Join(",",columnNames))
                    .Append("],[").Append(string.Join(",",arguments)).Append("]);");
                return true;
            }

            bool EmitPrint(PrintStatement print){
                var expression=binder.BindScalar(print.Expression,scope,aggregateAllowed:false);
                SqlTypeDescriptor target;
                switch(expression.Type.Name){
                    case "nvarchar":case "nchar":case "ntext":case "null":
                        target=SqlTypeRules.NVarChar(4000,catalog.DatabaseCollation);break;
                    case "varchar":case "char":case "text":case "tinyint":case "smallint":case "int":case "bigint":case "decimal":case "numeric":
                        target=SqlTypeRules.VarChar(8000,catalog.DatabaseCollation);break;
                    default:return false;
                }
                var converted=binder.Convert(expression,target,print.Expression,explicitConversion:true);
                emitted.Append("sqlOutput.Print(").Append(emitter.ScalarResult(converted)).Append(");");
                return true;
            }
        }catch(Exception error) when(error is TranslationUnsupportedException or FormatException or OverflowException or InvalidOperationException or ArgumentException){
            return false;
        }
    }

    private static HashSet<string> DeclaredSysnameParameters(string definition){
        using var reader=new StringReader(definition);
        var script=new TSql180Parser(true).Parse(reader,out var errors);
        return errors.Count==0&&script is TSqlScript{Batches:[{Statements:[ProcedureStatementBody procedure]}]}
            ?procedure.Parameters.Where(static p=>p.DataType is UserDataTypeReference{ Name.Identifiers:[var type] }
                &&type.Value.Equals("sysname",StringComparison.OrdinalIgnoreCase)).Select(static p=>p.VariableName.Value).ToHashSet(StringComparer.Ordinal)
            :new(StringComparer.Ordinal);
    }

    private static bool TryTranslateProcedure(RoutineName routine,TranslationCatalog catalog,IReadOnlyList<RoutineCatalog> schemaRoutines,out string body,out string?[] defaults,
        out SqlServerProcedureOptions options,out bool sqlServerRestoreOnly){
        body="";
        defaults=[];
        var ownerRestore=false;
        sqlServerRestoreOnly=false;
        options=SqlServerProcedureOptions.None;
        using var reader=new StringReader(routine.Source.Definition!);
        var script=new TSql180Parser(true).Parse(reader,out var errors);
        if(errors.Count!=0||script is not TSqlScript{Batches:[{Statements:[ProcedureStatementBody{
            IsForReplication:false,ProcedureReference.Number:null,MethodSpecifier:null,StatementList:{} statements
        } procedure]}]}||procedure.Parameters.Count!=routine.Source.Parameters.Count){
            return false;
        }
        if(SqlServerProcedureSequence.ReadDboStatistics(routine.Source,procedure) is not null){
            sqlServerRestoreOnly=true;
            return true;
        }
        if(SqlServerTransactionalProcedure.IsFullTextSearch(routine.Source.SchemaName,routine.Source.Name)&&
            SqlServerTransactionalProcedure.FullTextDefaults(procedure) is not null&&
            SqlServerTransactionalProcedure.Read(routine.Source,procedure) is not null){
            sqlServerRestoreOnly=true;
            return true;
        }
        if(SqlServerTransactionalProcedure.IsSalesOrderInsert(routine.Source.SchemaName,routine.Source.Name)){
            if(SqlServerTransactionalProcedure.SalesOrderDefaults(procedure,routine.Source.Name=="usp_InsertSalesOrder_inmem") is null
                ||SqlServerTransactionalProcedure.Read(routine.Source,procedure) is null){return false;}
            sqlServerRestoreOnly=true;
            return true;
        }
        if(SqlServerTransactionalProcedure.IsDiagramProcedure(routine.Source.SchemaName,routine.Source.Name)){
            if(SqlServerTransactionalProcedure.DiagramDefaults(routine.Source.Name,procedure) is null
                ||SqlServerTransactionalProcedure.ReadDiagram(routine.Source,procedure) is null){return false;}
            sqlServerRestoreOnly=true;
            return true;
        }
        var simulationPopulation=SqlServerTransactionalProcedure.IsSimulationPopulation(routine.Source.SchemaName,routine.Source.Name);
        if(routine.Source.Parameters.Any(parameter=>parameter.Type.RuntimeType is{} type&&
            (!simulationPopulation||type!=typeof(SqlServer.Types.Bit)))){return false;}
        if(procedure.Options.Count!=0&&!SqlServerTransactionalProcedure.IsNativeShipInfo(routine.Source.SchemaName,routine.Source.Name)){
            if(procedure.Options is not [ExecuteAsProcedureOption{ExecuteAs.ExecuteAsOption:ExecuteAsOption.Owner}]||routine.Source.OwnerName!="dbo"){return false;}
            ownerRestore=true;
        }
        var declared=routine.Source.Parameters.OrderBy(static p=>p.Ordinal).ToArray();
        defaults=new string?[declared.Length];
        for(var i=0;i<declared.Length;i++){
            if((declared[i].IsTableValued?!SqlServerTransactionalProcedure.IsWebsiteTableParameter(routine.Source.SchemaName,routine.Source.Name,procedure.Parameters[i])
                    :procedure.Parameters[i].Modifier!=ParameterModifier.None)
                ||procedure.Parameters[i].Value is not(null or NullLiteral or StringLiteral or IntegerLiteral or NumericLiteral or RealLiteral or BinaryLiteral)
                ||!procedure.Parameters[i].VariableName.Value.Equals(declared[i].Name,StringComparison.Ordinal)){return false;}
            defaults[i]=procedure.Parameters[i].Value switch{
                null=>null,
                StringLiteral text when declared[i].Type.Kind==DatabaseTypeKind.String=>Literal(text.Value),
                IntegerLiteral number when declared[i].Type.Kind==DatabaseTypeKind.Int16&&short.TryParse(number.Value,out _)=>number.Value,
                IntegerLiteral number when declared[i].Type.Kind==DatabaseTypeKind.Int32&&int.TryParse(number.Value,out _)=>number.Value,
                IntegerLiteral number when declared[i].Type.Kind==DatabaseTypeKind.Int64&&long.TryParse(number.Value,out _)=>number.Value+"L",
                IntegerLiteral number when SqlServerTransactionalProcedure.IsShipInfoWrapper(routine.Source.SchemaName,routine.Source.Name)
                    &&declared[i].Name=="@TaxRate"&&int.TryParse(number.Value,out _)=>number.Value,
                NullLiteral when declared[i].Type.IsNullable=>"null",
                _=>""
            };
        }
        while(statements.Statements is [BeginEndBlockStatement{StatementList:{} nested}]){statements=nested;}
        if(ownerRestore&&SqlServerRoleMaintenanceDefinition.Read(routine.Source,procedure) is not null){
            sqlServerRestoreOnly=true;
            return true;
        }
        if(ownerRestore&&SqlServerPolicyRemoval.Read(routine.Source,procedure,statements.Statements) is not null){
            sqlServerRestoreOnly=true;
            return true;
        }
        if(ownerRestore&&SqlServerPolicyApplication.Read(routine.Source,procedure,statements.Statements,schemaRoutines) is not null){
            sqlServerRestoreOnly=true;
            return true;
        }
        if(SqlServerAuditMaintenance.Read(routine.Source,procedure) is not null){
            sqlServerRestoreOnly=true;
            return true;
        }
        if(ownerRestore&&SqlServerFullTextConfiguration.Read(routine.Source,procedure) is not null){
            sqlServerRestoreOnly=true;
            return true;
        }
        if(ownerRestore&&SqlServerSimulationCleanup.Read(routine.Source,procedure,statements.Statements) is not null){
            sqlServerRestoreOnly=true;
            return true;
        }
        if(!ownerRestore&&SqlServerWarehouseInMemoryConfiguration.Read(routine.Source,procedure) is not null){
            sqlServerRestoreOnly=true;
            return true;
        }
        if(ownerRestore&&SqlServerSimulationInstallation.Read(routine.Source,procedure) is not null){
            sqlServerRestoreOnly=true;
            return true;
        }
        if(ownerRestore&&SqlServerColumnstoreMaintenance.Read(routine.Source,procedure) is not null){
            sqlServerRestoreOnly=true;
            return true;
        }
        if(!ownerRestore&&SqlServerTemporalDeactivation.Read(routine.Source,procedure) is not null){
            sqlServerRestoreOnly=true;
            return true;
        }
        if(!ownerRestore&&SqlServerTemporalReactivation.Read(routine.Source,procedure,statements.Statements) is not null){
            sqlServerRestoreOnly=true;
            return true;
        }
        if(SqlServerTransactionalProcedure.Read(routine.Source,procedure) is not null){
            sqlServerRestoreOnly=true;
            return true;
        }
        if(!ownerRestore&&SqlServerStockLevel.Read(routine.Source,procedure) is not null){
            sqlServerRestoreOnly=true;
            return true;
        }
        if(ownerRestore&&SqlServerTemporalChangeProgram.Read(procedure,routine.Source) is not null){
            sqlServerRestoreOnly=true;
            return true;
        }
        if(!ownerRestore&&SqlServerSequenceMaintenance.Read(procedure,routine.Source) is not null){
            sqlServerRestoreOnly=true;
            return true;
        }
        if(ownerRestore&&SqlServerDateDimensionPopulation.Read(procedure,routine.Source) is not null){
            sqlServerRestoreOnly=true;
            return true;
        }
        if(ownerRestore&&SqlServerStagedDimensionMigration.Read(procedure,routine.Source) is not null){
            sqlServerRestoreOnly=true;
            return true;
        }
        if(ownerRestore&&SqlServerStagedFactMigration.Read(procedure,routine.Source) is not null){
            sqlServerRestoreOnly=true;
            return true;
        }
        if(ownerRestore&&SqlServerLineageAllocation.Read(procedure,routine.Source) is not null){
            sqlServerRestoreOnly=true;
            return true;
        }
        if(ownerRestore&&SqlServerEtlReseed.Read(procedure,routine.Source) is not null){
            sqlServerRestoreOnly=true;
            return true;
        }
        if(!ownerRestore&&SqlServerPolybaseConfiguration.Read(procedure,routine.Source) is not null){
            sqlServerRestoreOnly=true;
            return true;
        }
        if(ownerRestore&&SqlServerPartitionedColumnstoreConfiguration.Read(procedure,routine.Source) is not null){
            sqlServerRestoreOnly=true;
            return true;
        }
        if(ownerRestore&&SqlServerTransactionPartitionMaintenance.Read(routine.Source,procedure) is not null){
            sqlServerRestoreOnly=true;
            return true;
        }
        if(!ownerRestore&&SqlServerProcedureSequence.Read(routine.Source,statements.Statements) is not null){
            sqlServerRestoreOnly=true;
            return true;
        }
        if(!ownerRestore&&SqlServerInMemoryConfiguration.Read(procedure,routine.Source) is not null){
            sqlServerRestoreOnly=true;
            return true;
        }
        if(ownerRestore&&SqlServerLargeSalePopulation.Read(procedure,routine.Source) is not null){
            sqlServerRestoreOnly=true;
            return true;
        }
        if(routine.Source.HasMutation){return false;}
        var rowCount=0;
        IfStatement? conditional=null;
        TSqlStatement statement;
        if(ownerRestore&&statements.Statements is [
            PredicateSetStatement{Options:SetOptions.NoCount,IsOn:true},
            PredicateSetStatement{Options:SetOptions.XactAbort,IsOn:true},
            SelectStatement ownerQuery,ReturnStatement{Expression:IntegerLiteral{Value:"0"}}
        ]){
            options=SqlServerProcedureOptions.NoCount|SqlServerProcedureOptions.XactAbort|SqlServerProcedureOptions.ReturnZero;
            statement=ownerQuery;
        }else if(ownerRestore&&statements.Statements is [
            PredicateSetStatement{Options:SetOptions.NoCount,IsOn:true},
            PredicateSetStatement{Options:SetOptions.XactAbort,IsOn:true},
            SelectStatement guardedQuery,
            IfStatement{ElseStatement:null,Predicate:BooleanComparisonExpression{ComparisonType:BooleanComparisonType.Equals,
                FirstExpression:GlobalVariableExpression{Name:var rowCountName},SecondExpression:IntegerLiteral{Value:"0"}},
                ThenStatement:BeginEndBlockStatement{StatementList.Statements:[PrintStatement{Expression:StringLiteral{IsNational:true}},
                    ThrowStatement{ErrorNumber:IntegerLiteral{Value:var errorNumber},Message:StringLiteral{IsNational:true},State:IntegerLiteral{Value:var errorState}},
                    ReturnStatement{Expression:UnaryExpression{UnaryExpressionType:UnaryExpressionType.Negative,Expression:IntegerLiteral{Value:"1"}}}]}},
            ReturnStatement{Expression:IntegerLiteral{Value:"0"}}
        ]&&string.Equals(rowCountName,"@@ROWCOUNT",StringComparison.OrdinalIgnoreCase)
            &&int.TryParse(errorNumber,out var number)&&number>=50000&&byte.TryParse(errorState,out var state)){
            options=SqlServerProcedureOptions.NoCount|SqlServerProcedureOptions.XactAbort|SqlServerProcedureOptions.ReturnZero;
            statement=guardedQuery;
        }else if(ownerRestore){
            return false;
        }else if(statements.Statements is [var only]){
            statement=only;
        }else if(statements.Statements is [PredicateSetStatement{Options:SetOptions.NoCount,IsOn:true},SelectStatement noCountQuery]){
            statement=noCountQuery;
            options=SqlServerProcedureOptions.NoCount;
        }else if(statements.Statements is [SetRowCountStatement{NumberRows:IntegerLiteral limit},var query]
            &&int.TryParse(limit.Value,global::System.Globalization.NumberStyles.None,global::System.Globalization.CultureInfo.InvariantCulture,out rowCount)){
            statement=query;
        }else if(statements.Statements is [IfStatement{ElseStatement:null} branch,var result]){
            conditional=branch;
            statement=result;
        }else{
            return false;
        }
        if(statement is not SelectStatement{Into:null,On:null,ComputeClauses.Count:0,
            QueryExpression:var queryExpression} resultStatement||
            queryExpression is not (QuerySpecification{UniqueRowFilter:not UniqueRowFilter.Distinct,WindowClause:null}
                or BinaryQueryExpression{BinaryQueryExpressionType:BinaryQueryExpressionType.Union,All:true})){
            return false;
        }
        CommonTableExpression? cte=null;
        var maxRecursion=100;
        if(resultStatement.WithCtesAndXmlNamespaces is{} with){
            if(with is not{CommonTableExpressions:[var single],XmlNamespaces:null,ChangeTrackingContext:null}||conditional is not null||rowCount!=0
                ||queryExpression is not QuerySpecification){return false;}
            cte=single;
            if(resultStatement.OptimizerHints is [LiteralOptimizerHint{HintKind:OptimizerHintKind.MaxRecursion,Value:IntegerLiteral limit}]){
                if(!int.TryParse(limit.Value,out maxRecursion)||maxRecursion is <0 or >32767){return false;}
            }else if(resultStatement.OptimizerHints.Count!=0){
                return false;
            }
        }else if(resultStatement.OptimizerHints.Count!=0){
            return false;
        }
        try{
            var names=RoutineParameterNames(routine.Source,hasReceiver:true);
            var variables=new Dictionary<string,BoundExpression>(StringComparer.Ordinal);
            foreach(var parameter in declared){
                var type=SqlServerRoutineCompiler.ExpressionType(parameter.Type,catalog.DatabaseCollation);
                var name=names[parameter.Name];
                var expression=$"({SqlTypeRules.ClrType(type)}){name}";
                if(type.Name=="date"){expression=$"global::Seamless.Database.SqlServer.Functions.SqlTemporal.FromDateOnly({name})";}
                variables.Add(parameter.Name,new BoundLiteral(expression,type));
            }
            var binder=new SqlBinder(catalog,variables:variables,useDefaultSession:false,useDefaultCalendarSettings:true){AllowSqlServerRestoreAsOf=ownerRestore};
            var emitter=new CSharpEmitter(){TextRules=catalog.TextRules};
            var prefix="";
            if(conditional is not null){
                var assignment=conditional.ThenStatement;
                if(assignment is BeginEndBlockStatement{StatementList.Statements:[var single]}){assignment=single;}
                if(assignment is not SelectStatement{Into:null,On:null,WithCtesAndXmlNamespaces:null,ComputeClauses.Count:0,OptimizerHints.Count:0,
                    QueryExpression:QuerySpecification{FromClause:null,WhereClause:null,OrderByClause:null,OffsetClause:null,TopRowFilter:null,
                        GroupByClause:null,HavingClause:null,ForClause:null,WindowClause:null,UniqueRowFilter:UniqueRowFilter.NotSpecified,
                        SelectElements:[SelectSetVariable{AssignmentKind:AssignmentKind.Equals,Variable.Name:var target,Expression:var expression}]}}
                    ||!variables.TryGetValue(target,out var parameter)){return false;}
                var scalarScope=new BoundScope(null);
                var condition=emitter.ConditionResult(binder.BindBoolean(conditional.Predicate,scalarScope,aggregateAllowed:false));
                var value=binder.Convert(binder.BindScalar(expression,scalarScope,aggregateAllowed:false),parameter.Type,expression,explicitConversion:true);
                prefix=$"if({condition}){{{names[target]}={emitter.ScalarResult(value)};}}";
            }
            const string frontier="__seamlessCteFrontier";
            const string rows="__seamlessCteRows";
            (BoundSelect Anchor,BoundSelect Step,SqlTypeDescriptor[] Types)? recursion=null;
            if(cte is not null){
                if(names.Values.Any(name=>name is frontier or rows)){return false;}
                recursion=binder.BindRecursiveCte(cte,frontier,rows);
            }
            var (bound,order,resultColumns,top)=binder.BindProcedureResult(queryExpression);
            if(binder.Warnings.Count!=0||top.HasValue&&recursion is not null){return false;}
            if(ownerRestore){
                sqlServerRestoreOnly=true;
                return true;
            }
            var declaredColumns=routine.Source.ResultColumns;
            var useDeclaredColumns=(recursion is not null||bound is BoundSetQuery)&&declaredColumns.Count==bound.Items.Count
                &&declaredColumns.Select(column=>column.Name).SequenceEqual(bound.Items.Select(item=>item.Name),StringComparer.Ordinal);
            var columns=bound.Items.Select((item,index)=>{
                var type=SqlTypeRules.IsNull(item.Expression.Type)?SqlTypeRules.Int:item.Expression.Type;
                var clr=CSharpEmitter.OutputType(type).TrimEnd('?');
                var nullable=!useDeclaredColumns||declaredColumns[index].Type.IsNullable;
                return $"global::Seamless.Database.ResultColumn.FromSql<{clr}>({CSharpNames.String(item.Name)},{(nullable?"true":"false")},{CSharpNames.String(type.Name)},{Number(type.Length)},{Number(type.Precision)},{Number(type.Scale)},{Literal(type.Collation)})";
            });
            var resultRows=emitter.ProcedureRows(bound);
            if(recursion is{} parts){
                var anchor=emitter.RecursiveCteRows(parts.Anchor,parts.Types);
                var step=emitter.RecursiveCteRows(parts.Step,parts.Types);
                resultRows=$"global::Seamless.Database.SqlServer.Functions.SqlRecursiveCte.Project({anchor},{frontier}=>{step},{rows}=>{resultRows},{Number(maxRecursion)})";
            }
            var resultExpression=$"new global::Seamless.Database.ResultSet([{string.Join(",",columns)}],{resultRows})";
            if(order.Length>0){
                var keys=order.Select(key=>$"({Number(key.Column)},{(key.Descending?"true":"false")})");
                var projection=resultColumns==bound.Items.Count?"":Number(resultColumns)+",";
                resultExpression+=$".WithSqlOrder({projection}{string.Join(",",keys)})";
            }
            if(top.HasValue){resultExpression+=$".WithSqlTop({Number(top)})";}
            if(rowCount>0){resultExpression+=$".WithSqlRowCount({Number(rowCount)})";}
            if(options==SqlServerProcedureOptions.NoCount){resultExpression+=".WithoutRowCountNotification()";}
            body=prefix.Length==0?$"=>{resultExpression};":$"{{{prefix}return {resultExpression};}}";
            return true;
        }catch(Exception error) when(error is TranslationUnsupportedException or FormatException or OverflowException or InvalidOperationException or ArgumentException){
            return false;
        }
        static string Number(int? value)=>value?.ToString(global::System.Globalization.CultureInfo.InvariantCulture)??"null";
    }

    // 中身を訳していない関数と手続きは、呼ぶと NotSupportedException になる。下書きは生成した呼び口そのもの。
    private static IEnumerable<CompatibilityIssue> XmlSchemaIssues(DatabaseCatalog catalog){
        var collections=catalog.XmlSchemaCollections.ToDictionary(static item=>(item.Schema,item.Name));
        var errors=new Dictionary<(string,string),string?>();
        foreach(var schema in catalog.Schemas){
            foreach(var table in schema.Tables){
                foreach(var column in table.Columns.Where(static column=>column.Type.XmlSchemaCollectionName is not null)){
                    var key=(column.Type.XmlSchemaCollectionSchema??"dbo",column.Type.XmlSchemaCollectionName!);
                    if(!errors.TryGetValue(key,out var reason)){
                        if(!collections.TryGetValue(key,out var collection)){
                            reason="取り込んだ XML スキーマコレクションの定義がありません。";
                        }else{
                            try{SqlServerImportedXmlChecks.Compile(collection.Definition);}
                            catch(Exception error)when(error is global::System.Xml.XmlException or global::System.Xml.Schema.XmlSchemaException){
                                reason=error.Message;
                            }
                        }
                        errors.Add(key,reason);
                    }
                    if(reason is null){continue;}
                    yield return new(CompatibilityObjectKind.Column,schema.Name,table.Name,column.Name,"XML_SCHEMA",
                        $"XML スキーマ {key.Item1}.{key.Item2} を読み込めないため、この列の XML 値の書き込みは拒否されます。{reason}",[]);
                }
            }
        }
    }

    // 対象外の手続きに何が含まれているかを、利用者が読める言葉で並べる。
    private static string OmittedProcedureReason(string definition,string reason){
        using var reader=new StringReader(definition);
        var features=new ProcedureFeatures();
        new TSql180Parser(true).Parse(reader,out _).Accept(features);
        return features.FullText
            ?"SQL Server の全文検索を使う手続きです。SeamlessDB にはこの検索が無いため、取り込みません。"
            :"C# に変換できない処理があるため、取り込みません。"+(reason.Length==0?"":"理由: "+reason)+
                (features.Names.Count==0?"":" 含まれる処理: "+string.Join("、",features.Names)+"。");
    }

    private sealed class ProcedureFeatures:TSqlFragmentVisitor{
        public List<string> Names{get;}=[];
        public bool FullText{get;private set;}
        private void Add(string name){if(!this.Names.Contains(name)){this.Names.Add(name);}}
        public override void Visit(FullTextTableReference node)=>this.FullText=true;
        public override void Visit(FullTextPredicate node)=>this.FullText=true;
        public override void Visit(DataModificationStatement node)=>this.Add("行の変更");
        public override void Visit(TryCatchStatement node)=>this.Add("失敗したときの処理 (TRY…CATCH)");
        public override void Visit(BeginTransactionStatement node)=>this.Add("取引の開始と確定");
        public override void Visit(ExecutableStringList node)=>this.Add("文字列で組み立てた SQL の実行");
        public override void Visit(DeclareCursorStatement node)=>this.Add("カーソル");
        public override void Visit(AlterTableStatement node)=>this.Add("表の定義の変更");
        public override void Visit(IndexStatement node)=>this.Add("索引の定義の変更");
    }

    private static IEnumerable<CompatibilityIssue> RoutineIssues(IReadOnlyList<GeneratedRoutineBinding> routines){
        foreach(var routine in routines.Where(static routine=>routine.OwnerRestore)){
            var procedure=routine.Kind==RoutineKind.StoredProcedure;
            yield return new(procedure?CompatibilityObjectKind.StoredProcedure:CompatibilityObjectKind.ScalarFunction,routine.SourceSchemaName,routine.SourceName,null,"ROUTINE_EXECUTE_AS_OWNER",
                procedure?"変換できます。所有者の権限の機能が無いため、まだ実行できません。"
                    :"SQL Server へ復元すると所有者の権限で実行されます。SeamlessDB では所有者としての実行を拒否します。",[]);
        }
        foreach(var routine in routines.Where(static routine=>routine.IsStub)){
            var kind=routine.Kind switch{
                RoutineKind.ScalarFunction=>CompatibilityObjectKind.ScalarFunction,
                RoutineKind.TableFunction=>CompatibilityObjectKind.TableFunction,
                _=>CompatibilityObjectKind.StoredProcedure,
            };
            yield return new(kind,routine.SourceSchemaName,routine.SourceName,null,"ROUTINE_BODY",
                "生成した C# の呼び出し口は本体未実装です。元の SQL の保存可否はルーチン一覧で確認できます。"+
                (routine.CompilationDiagnostic is{} diagnostic?$" 理由 {diagnostic}":""),
                [new("ManualCSharp",$"{routine.DeclaringTypeName}.{routine.MethodName} の中身を C# で書く。呼び口は生成してある。",routine.CSharpSource.Trim())]);
        }
    }
}
