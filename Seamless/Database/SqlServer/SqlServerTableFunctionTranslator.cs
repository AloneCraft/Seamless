using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.SqlServer;

/// <summary>SQL Server の、行の集まりを返す関数の定義を C# の本体へ訳す。</summary>
internal static class SqlServerTableFunctionTranslator{
    internal static TranslatedTableFunction Translate(RoutineCatalog definition,IReadOnlyList<ColumnCatalog> resultColumns,TranslationCatalog catalog,
        IReadOnlyDictionary<string,string> names,string rowType){
        using var reader=new StringReader(definition.Definition!);
        var parsed=new TSql180Parser(true).Parse(reader,out var errors);
        if(errors.Count!=0){return new(null,errors[0].Message);}
        if(parsed is not TSqlScript{Batches:[{Statements:[FunctionStatementBody{MethodSpecifier:null} function]}]}
            ||resultColumns.Count==0||function.Parameters.Count!=definition.Parameters.Count
            ||function.Name.BaseIdentifier.Value!=definition.Name
            ||(function.Name.SchemaIdentifier?.Value??"dbo")!=definition.SchemaName){
            return new(null,"テーブル値関数の SQL 定義と目録が一致しません。");
        }
        var parameters=definition.Parameters.OrderBy(parameter=>parameter.Ordinal).ToArray();
        const string outputRow="__seamlessFunctionRow";
        if(names.Values.Contains(outputRow,StringComparer.Ordinal)){return new(null,"引数名が結果表の変数名と重なっています。");}
        var variables=new Dictionary<string,BoundExpression>(StringComparer.Ordinal);
        try{
            for(var index=0;index<parameters.Length;index++){
                var parameter=parameters[index];
                if(parameter.IsOutput||parameter.IsTableValued||!string.Equals(parameter.Name,function.Parameters[index].VariableName.Value,StringComparison.Ordinal)){
                    return new(null,"テーブル値関数の引数メタデータが定義と一致しません。");
                }
                var type=SqlServerRoutineCompiler.ExpressionType(parameter.Type,catalog.DatabaseCollation);
                var name=names[parameter.Name];
                var value=type.Name=="date"?$"global::Seamless.Database.SqlServer.Functions.SqlTemporal.FromDateOnly({name})":$"({SqlTypeRules.ClrType(type)}){name}";
                variables.Add(parameter.Name,new BoundLiteral(value,type));
            }
            var binder=new SqlBinder(catalog,variables:variables,useDefaultSession:false,useDefaultCalendarSettings:true,useAuthenticatedRoutineSession:true);
            var emitter=new CSharpEmitter(tableRoutine:true){TextRules=catalog.TextRules};
            var columns=resultColumns.Select(column=>column.Type).ToArray();
            var types=columns.Select(column=>SqlServerRoutineCompiler.ExpressionType(column,catalog.DatabaseCollation)).ToArray();
            // 長さの決まった文字の列。
            var sized=types.Select(static type=>type is{Name:"varchar" or "char" or "nchar" or "nvarchar",Length:>0}?type:null).ToArray();
            var unique=false;
            if(function.ReturnType is SelectFunctionReturnType{SelectStatement:{
                WithCtesAndXmlNamespaces:null,Into:null,OptimizerHints.Count:0,QueryExpression:var inlineQuery}}){
                if(function.Options.Any(option=>option.OptionKind is not (FunctionOptionKind.SchemaBinding or FunctionOptionKind.NativeCompilation))){
                    return new(null,"インラインテーブル値関数のオプションが未対応です。");
                }
                var schemaBinding=function.Options.Any(static option=>option.OptionKind==FunctionOptionKind.SchemaBinding);
                var native=function.Options.Any(static option=>option.OptionKind==FunctionOptionKind.NativeCompilation);
                if(native&&!schemaBinding){return new(null,"ネイティブ関数には SCHEMABINDING が必要です。");}
                var inlineBody=ResultRows(inlineQuery,requireColumnNames:true,inline:true);
                if(binder.Warnings.Count>0){return new(null,binder.Warnings[0].Message);}
                return function.Parameters.All(static parameter=>parameter.Value is null)
                    ?new(inlineBody,null){ReturnsUniqueRows=unique,SchemaBinding=schemaBinding,IsNative=native}:new(inlineBody,null){ReturnsUniqueRows=unique};
            }
            if(function is not{Options.Count:0,ReturnType:TableValuedFunctionReturnType{DeclareTableVariableBody:
                {VariableName.Value:var target,Definition:{TableConstraints.Count:0,Indexes.Count:0,SystemTimePeriod:null,ColumnDefinitions:var declarations}}},
                StatementList:{} statements}||declarations.Count!=resultColumns.Count){
                return new(null,"単一 SELECT または単純な戻り表を持つテーブル値関数の定義が必要です。");
            }
            for(var index=0;index<declarations.Count;index++){
                var column=declarations[index];
                if(column.ColumnIdentifier.Value!=resultColumns[index].Name||column.Constraints.Any(constraint=>constraint is not NullableConstraintDefinition)
                    ||column.DefaultConstraint is not null||column.ComputedColumnExpression is not null||column.IdentityOptions is not null
                    ||column.Index is not null||column.IsRowGuidCol||column.StorageOptions is not null||column.Collation is not null){
                    return new(null,"戻り表に未対応の列定義または制約があります。");
                }
            }
            for(var index=0;index<columns.Length;index++){
                if(columns[index] is{Kind:DatabaseTypeKind.String,RuntimeType:null,SqlTypeName:"nvarchar",MaximumLength:>0 and <=4000} text){
                    columns[index]=text with{DeclaresLength=true};
                }
            }
            var body=new StringBuilder();
            var statementList=statements.Statements;
            while(statementList is [BeginEndBlockStatement{StatementList:{} nested}]){statementList=nested.Statements;}
            if(statementList.Count==0||statementList[^1] is not ReturnStatement{Expression:null}){
                return new(null,"テーブル値関数の最後に RETURN が必要です。");
            }
            foreach(var statement in statementList.Take(statementList.Count-1)){Append(statement);}
            if(binder.Warnings.Count>0){return new(null,binder.Warnings[0].Message);}
            return new($"{body}yield break;",null){
                ColumnTypes=columns,HasStatements=function.Parameters.All(static parameter=>parameter.Value is null)
            };

            string ResultRows(QueryExpression query,bool requireColumnNames,bool inline=false){
                if(binder.BindQuery(query,null) is not BoundSelect{Distinct:false} select){
                    throw SqlBinder.Unsupported(query,"SQLT116","テーブル値関数の集合演算または DISTINCT");
                }
                unique=inline&&RowRepetition.ReturnsSet(select);
                if(select.Items.Count!=types.Length){throw SqlBinder.Unsupported(query,"SQLT116","テーブル値関数の結果列数");}
                for(var index=0;index<types.Length;index++){
                    var item=select.SelectItems[index];
                    if(requireColumnNames&&item.Name!=resultColumns[index].Name){
                        throw SqlBinder.Unsupported(query,"SQLT116","テーブル値関数の結果列名と目録が一致しません");
                    }
                    // 目録と違う型の列は、値を変えて返すので、重ならないことの証明に使えない。
                    unique&=SqlViewTranslator.SameType(item.Expression.Type,types[index]);
                    BoundExpression converted;
                    if(!inline&&sized[index] is{} target&&SqlTypeRules.IsString(item.Expression.Type)){
                        // 長さの決まった列へ入れる文字は、ここで切らず、空白でも埋めない。どちらも、行を作るときに FitString が行う。
                        converted=binder.Convert(item.Expression,target with{Name=SqlTypeRules.IsUnicode(target)?"nvarchar":"varchar",Length=-1},query);
                    }else{
                        converted=binder.Convert(item.Expression,types[index],query,explicitConversion:true);
                    }
                    select.SelectItems[index]=item with{Expression=converted};
                }
                if(inline&&select is {From:BoundUnitFrom,Where:null,GroupBy.Count:0,Having:null,HasAggregates:false}
                    &&columns.All(static column=>column is {Kind:DatabaseTypeKind.Int32,IsNullable:false,RuntimeType:null})){
                    var values=select.Items.Select(static item=>IntegerConstant(item.Expression)).ToArray();
                    if(values.All(static value=>value is not null)){
                        return $"return global::Seamless.Linq.Set.Of(new {rowType}({string.Join(",",values)}));";
                    }
                }
                if(!inline){return emitter.ReadTableRoutineRows(select,rowType,columns,sized);}
                var rows=emitter.TableRoutineRows(select,rowType,columns);
                if(unique){return $"return global::Seamless.Linq.Set.Distinct({rows});";}
                return $"return {rows};";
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
            return new(null,error.Message);
        }
    }
}
