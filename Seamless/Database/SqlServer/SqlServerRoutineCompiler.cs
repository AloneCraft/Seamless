using Microsoft.Data.SqlClient;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Seamless.Database.Rdbms;
using SqlParser;
using SqlParser.Ast;
using SqlParser.Dialects;
using SqlParser.Tokens;
using Seamless.Database.SqlTranslation;
using CSharpSyntax=Microsoft.CodeAnalysis.CSharp.Syntax;
using ScriptDom=Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Seamless.Database.SqlServer;

/// <summary>SQL Server のスカラー関数を生成時に型付き C# へ変換する。</summary>
public static partial class SqlServerRoutineCompiler{
    public const string CompilerProfile="SqlServerScalarTinyintCaseNvarcharV1";
    internal const string ScalarExpressionProfile="SqlServerScalarExpressionV1";
    private const string OwnerRestoreProfile="SqlServerScalarOwnerRestoreV1";
    public static bool TryCompile(RoutineCatalog routine,out GeneratedRoutineImplementation?implementation,out string?reason)=>
        TryCompile(routine,null,out implementation,out reason);

    internal static bool TryCompile(RoutineCatalog routine,string? databaseCollation,out GeneratedRoutineImplementation?implementation,out string?reason,bool keepsDecimals=false)=>
        TryCompile(routine,databaseCollation,null,out implementation,out reason,keepsDecimals);

    internal static bool TryCompileWithReader(RoutineCatalog routine,TranslationCatalog catalog,out string? body,out string? reason,out bool owner){
        var supported=TryCompile(routine,catalog.DatabaseCollation,catalog,out var implementation,out reason);
        body=implementation?.CSharpBody;
        owner=implementation?.CompilerProfile==OwnerRestoreProfile;
        return supported;
    }

    private static bool TryCompile(RoutineCatalog routine,string? databaseCollation,TranslationCatalog? readerCatalog,out GeneratedRoutineImplementation?implementation,out string?reason,bool keepsDecimals=false){
        ArgumentNullException.ThrowIfNull(routine);
        implementation=null;reason=null;
        try{
            implementation=Compile(routine,databaseCollation,readerCatalog,keepsDecimals);return true;
        }catch(Unsupported exception){reason=exception.Message;return false;}
        catch(TranslationUnsupportedException exception){reason=exception.Diagnostic.Message;return false;}
        catch(ParserException exception){reason="CASE parser: "+exception.Message;return false;}
        catch(TokenizeException exception){reason="Tokenizer: "+exception.Message;return false;}
    }

    internal static bool HasSupportedProfile(RoutineCatalog routine){
        if(routine.Kind!=RoutineKind.ScalarFunction||routine.ReturnType is null||routine.ResultColumns.Count!=0||routine.HasMutation||routine.Parameters.Any(static p=>p.IsOutput||p.IsTableValued)){return false;}
        return routine.Implementation?.CompilerProfile switch{
            ScalarExpressionProfile=>true,
            CompilerProfile=>routine.Parameters.Count==1&&routine.Parameters[0].Type.Kind==DatabaseTypeKind.Byte&&routine.ReturnType.Kind==DatabaseTypeKind.String,
            _=>false
        };
    }

    internal static bool CanInferAnsiResultsFrom(string? sqlType)=>sqlType is "tinyint" or "smallint" or "int" or "bigint";

    // 整数と ASCII のリテラルだけを使う ANSI 文字列の式は、幅とスキーマ結合を C# 本体から導出できる。
    internal static int? BoundedAnsiResultWidth(CSharpSyntax.BlockSyntax? body,CSharpSyntax.ExpressionSyntax? expression=null){
        const string functions="global::Seamless.Database.SqlServer.Functions.";
        if(body is not null){
            if(body.Statements.LastOrDefault() is not CSharpSyntax.ReturnStatementSyntax{Expression:{} returned}){return null;}
            foreach(var statement in body.Statements.SkipLast(1)){
                if(statement is CSharpSyntax.LocalDeclarationStatementSyntax{Declaration.Variables:[{Initializer.Value:{} initial}]}
                    &&IsScalar(initial)){continue;}
                if(statement is CSharpSyntax.ExpressionStatementSyntax{Expression:CSharpSyntax.AssignmentExpressionSyntax{
                    Left:CSharpSyntax.IdentifierNameSyntax,OperatorToken.RawKind:(int)Microsoft.CodeAnalysis.CSharp.SyntaxKind.EqualsToken,Right:var value}}
                    &&IsScalar(value)){continue;}
                return null;
            }
            expression=Unwrap(returned);
            if(expression is CSharpSyntax.IdentifierNameSyntax local&&body.Statements.Count>1
                &&body.Statements[^2] is CSharpSyntax.ExpressionStatementSyntax{Expression:CSharpSyntax.AssignmentExpressionSyntax{
                    Left:CSharpSyntax.IdentifierNameSyntax target,Right:var assigned}}&&target.Identifier.ValueText==local.Identifier.ValueText){
                expression=assigned;
            }
        }
        if(expression is null||!IsScalar(expression)||Unwrap(expression) is not CSharpSyntax.InvocationExpressionSyntax{
            ArgumentList.Arguments:[_,{Expression:CSharpSyntax.LiteralExpressionSyntax length}]} result
            ||CallName(result) is not (functions+"ConversionFunctions.TruncateAnsi" or functions+"ConversionFunctions.IntegerToString")
            ||length.Token.Value is not int width||width is <1 or >8000){return null;}
        return width;

        static CSharpSyntax.ExpressionSyntax Unwrap(CSharpSyntax.ExpressionSyntax value)=>value switch{
            CSharpSyntax.ParenthesizedExpressionSyntax parentheses=>Unwrap(parentheses.Expression),
            CSharpSyntax.CastExpressionSyntax cast=>Unwrap(cast.Expression),
            _=>value
        };
        static string CallName(CSharpSyntax.InvocationExpressionSyntax call)=>string.Concat(call.Expression.DescendantTokens().Select(static token=>token.Text));
        static bool IsInvariant(CSharpSyntax.InvocationExpressionSyntax call)=>call.ArgumentList.Arguments is [{Expression:CSharpSyntax.MemberAccessExpressionSyntax culture}]
            &&string.Concat(culture.DescendantTokens().Select(static token=>token.Text))=="global::System.Globalization.CultureInfo.InvariantCulture";
        static bool IsScalar(CSharpSyntax.ExpressionSyntax value)=>value switch{
            CSharpSyntax.IdentifierNameSyntax=>true,
            CSharpSyntax.LiteralExpressionSyntax literal=>literal.Token.Value switch{
                string text=>text.All(char.IsAscii),
                char character=>char.IsAscii(character),
                _=>true
            },
            CSharpSyntax.ParenthesizedExpressionSyntax parentheses=>IsScalar(parentheses.Expression),
            CSharpSyntax.CheckedExpressionSyntax guarded=>IsScalar(guarded.Expression),
            CSharpSyntax.BinaryExpressionSyntax both=>IsScalar(both.Left)&&IsScalar(both.Right),
            CSharpSyntax.PrefixUnaryExpressionSyntax sign=>IsScalar(sign.Operand),
            CSharpSyntax.ConditionalExpressionSyntax choice=>IsScalar(choice.Condition)&&IsScalar(choice.WhenTrue)&&IsScalar(choice.WhenFalse),
            // 値 is {} v は、NULL でないことを確かめて名前を付けるだけ。
            CSharpSyntax.IsPatternExpressionSyntax{Pattern:CSharpSyntax.RecursivePatternSyntax{Type:null,PositionalPatternClause:null,PropertyPatternClause.Subpatterns.Count:0}} test=>IsScalar(test.Expression),
            // 整数の ToString(CultureInfo.InvariantCulture)。
            CSharpSyntax.ConditionalAccessExpressionSyntax{WhenNotNull:CSharpSyntax.InvocationExpressionSyntax{Expression:CSharpSyntax.MemberBindingExpressionSyntax{Name.Identifier.ValueText:"ToString"}} text} optional
                =>IsInvariant(text)&&IsScalar(optional.Expression),
            CSharpSyntax.InvocationExpressionSyntax{Expression:CSharpSyntax.MemberAccessExpressionSyntax{Name.Identifier.ValueText:"ToString"} member} text=>IsInvariant(text)&&IsScalar(member.Expression),
            CSharpSyntax.CastExpressionSyntax{Type:CSharpSyntax.PredefinedTypeSyntax or CSharpSyntax.NullableTypeSyntax{ElementType:CSharpSyntax.PredefinedTypeSyntax}} cast=>IsScalar(cast.Expression),
            CSharpSyntax.InvocationExpressionSyntax call=>CallName(call) is functions+"ConversionFunctions.TruncateAnsi" or functions+"ConversionFunctions.IntegerToString"
                or functions+"StringFunctions.Replicate" or functions+"StringFunctions.DataLength" or functions+"SqlCollation.Get"
                or functions+"SqlArithmetic.Concat" or functions+"SqlArithmetic.Subtract"
                &&call.ArgumentList.Arguments.All(static argument=>IsScalar(argument.Expression)),
            _=>false
        };
    }

    internal static string? NativeSnapshotLanguage(RoutineCatalog routine){
        if(!HasSupportedProfile(routine)||!routine.IsSchemaBound||routine.Definition is not{} definition){return null;}
        using var text=new StringReader(definition);
        return new ScriptDom.TSql180Parser(true).Parse(text,out var errors) is
            ScriptDom.TSqlScript{Batches:[{Statements:[ScriptDom.FunctionStatementBody function]}]}&&errors.Count==0
            ?NativeSnapshotLanguage(function):null;
    }

    private static string? NativeSnapshotLanguage(ScriptDom.FunctionStatementBody function){
        if(function.Options.Count!=2||!function.Options.Any(static option=>option.OptionKind==ScriptDom.FunctionOptionKind.NativeCompilation)||
            !function.Options.Any(static option=>option.OptionKind==ScriptDom.FunctionOptionKind.SchemaBinding)||
            function.StatementList?.Statements is not [ScriptDom.BeginEndAtomicBlockStatement atomic]||atomic.Options.Count!=2||
            !atomic.Options.Any(static option=>option is ScriptDom.IdentifierAtomicBlockOption{OptionKind:ScriptDom.AtomicBlockOptionKind.IsolationLevel} isolation
                &&isolation.Value.Value.Equals("SNAPSHOT",StringComparison.OrdinalIgnoreCase))){
            return null;
        }
        return atomic.Options.OfType<ScriptDom.LiteralAtomicBlockOption>().SingleOrDefault(static option=>option.OptionKind==ScriptDom.AtomicBlockOptionKind.Language)
            ?.Value is ScriptDom.StringLiteral{Value:{Length:>0 and <=128} language}?language:null;
    }

    private static GeneratedRoutineImplementation Compile(RoutineCatalog routine,string? databaseCollation,TranslationCatalog? readerCatalog,bool keepsDecimals){
        var definition=routine.Definition;
        if(string.IsNullOrWhiteSpace(definition)||definition.Length>1048576){throw new Unsupported("SQL の定義がないか、変換できる長さを超えています。");}
        using var text=new StringReader(definition);
        var parsed=new ScriptDom.TSql180Parser(true).Parse(text,out var errors);
        if(errors.Count>0){var error=errors[0];throw new Unsupported($"SQL の構文エラー ({error.Line}:{error.Column}): {error.Message}");}
        if(routine.Kind!=RoutineKind.ScalarFunction){
            var features=new FullTextVisitor();
            parsed.Accept(features);
            if(features.Names.Count>0){throw new Unsupported($"SQL Server の全文検索関数 {string.Join("、",features.Names)} を C# から実行するには、全文索引と検索順位の実装が必要です。");}
            throw new Unsupported($"{routine.Kind} の本体の C# 変換には結果セットまたは手続き文の翻訳が必要です。");
        }
        if(routine.ReturnType is null||routine.HasMutation||routine.ResultColumns.Count!=0||routine.Parameters.Any(static p=>p.IsOutput||p.IsTableValued)){
            throw new Unsupported("読み取り専用スカラー関数の定義または引数メタデータが必要です。");
        }
        if(parsed is not ScriptDom.TSqlScript{Batches:[{Statements:[ScriptDom.FunctionStatementBody function]}]}
            ||function.ReturnType is not ScriptDom.ScalarFunctionReturnType||function.StatementList is null||function.MethodSpecifier is not null
            ||!string.Equals(function.Name.BaseIdentifier.Value,routine.Name,StringComparison.Ordinal)
            ||!string.Equals(function.Name.SchemaIdentifier?.Value??"dbo",routine.SchemaName,StringComparison.Ordinal)
            ||function.Parameters.Count!=routine.Parameters.Count){
            throw new Unsupported("スカラー関数の SQL 定義と目録が一致しません。");
        }
        if(SqlServerDiagramObjectFlags.Read(function) is{} diagram){
            var flags=string.Join(",",diagram.Flags.Select(flag=>
                $"({Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(flag.Object,true)},{flag.Value.ToString(CultureInfo.InvariantCulture)})"));
            var call=readerCatalog is null?"RestoreDiagramObjectFlags":$"DiagramObjectFlags<{readerCatalog.ContainerType}>";
            var body=$"return global::Seamless.Database.SqlServer.Functions.SecurityFunctions.{call}([{flags}]);";
            return new(body,Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(definition))),ScalarExpressionProfile);
        }
        if(function.Options.Any(static option=>option.OptionKind==ScriptDom.FunctionOptionKind.NativeCompilation)){
            if(readerCatalog is not null||NativeSnapshotLanguage(function) is null){
                throw new Unsupported("ネイティブ関数のアトミックブロックまたはオプションが未対応です。");
            }
            var atomic=((ScriptDom.BeginEndAtomicBlockStatement)function.StatementList.Statements[0]).StatementList.Statements;
            if(atomic is [ScriptDom.ReturnStatement{Expression:{} atomicReturn}]){
                return CompileExpression(routine,atomicReturn,definition,databaseCollation,nullOnNullInput:false);
            }
            return routine.ReturnType.SqlTypeName=="varchar"?CompileNativePadding(routine,atomic):CompileNativeStatus(routine,atomic);
        }
        var owner=false;
        if(function.Options.OfType<ScriptDom.ExecuteAsFunctionOption>()
            .FirstOrDefault(static option=>option.ExecuteAs.ExecuteAsOption!=ScriptDom.ExecuteAsOption.Caller) is{} execution){
            owner=readerCatalog is not null&&execution.ExecuteAs.ExecuteAsOption==ScriptDom.ExecuteAsOption.Owner&&routine.OwnerName=="dbo";
            if(!owner){
                throw new Unsupported($"スカラー関数の実行主体 EXECUTE AS {execution.ExecuteAs.ExecuteAsOption.ToString().ToUpperInvariant()} は C# の実行経路に未対応です。");
            }
        }
        var statements=function.StatementList.Statements;
        while(statements is [ScriptDom.BeginEndBlockStatement block]){statements=block.StatementList.Statements;}
        var nullOnNullInput=function.Options.Any(static option=>option.OptionKind==ScriptDom.FunctionOptionKind.ReturnsNullOnNullInput);
        if(readerCatalog is not null){
            if(statements.Count>0&&statements[^1] is ScriptDom.ReturnStatement{Expression:{} readerReturn}
                &&(owner||readerCatalog.ScalarRoutines.Count>0||statements.Any(static item=>item is ScriptDom.SelectStatement))){
                var implementation=CompileExpression(routine,readerReturn,definition,databaseCollation,nullOnNullInput,statements.Take(statements.Count-1),readerCatalog);
                if(!owner){return implementation;}
                return implementation with{
                    CSharpBody="global::Seamless.Database.SqlServer.Functions.SecurityFunctions.RequireSqlServerOwnerExecution();"+implementation.CSharpBody,
                    CompilerProfile=OwnerRestoreProfile
                };
            }
            throw new Unsupported("表を読む単純な SELECT 代入と RETURN 式が必要です。");
        }
        if(statements is [ScriptDom.ReturnStatement{Expression:{}expression}]){
            return CompileExpression(routine,expression,definition,databaseCollation,nullOnNullInput,keepsDecimals:keepsDecimals);
        }
        if(!nullOnNullInput&&routine.Parameters.Count==1&&routine.Parameters[0].Type.SqlTypeName=="tinyint"&&routine.ReturnType.SqlTypeName=="nvarchar"){
            return CompileCase(routine);
        }
        if(statements.Count>0&&statements[^1] is ScriptDom.ReturnStatement{Expression:{} returned}){
            return CompileExpression(routine,returned,definition,databaseCollation,nullOnNullInput,statements.Take(statements.Count-1),keepsDecimals:keepsDecimals);
        }
        throw new Unsupported("関数本体の最後に RETURN 式が必要です。");
    }

    private static GeneratedRoutineImplementation CompileExpression(RoutineCatalog routine,ScriptDom.ScalarExpression expression,string definition,string? collation,bool nullOnNullInput,
        IEnumerable<ScriptDom.TSqlStatement>? preceding=null,TranslationCatalog? readerCatalog=null,bool keepsDecimals=false){
        var variables=new Dictionary<string,BoundExpression>(StringComparer.Ordinal);
        var parameterNames=CSharpDatabaseGenerator.RoutineParameterNames(routine,hasReceiver:readerCatalog is not null);
        var identifiers=new HashSet<string>(StringComparer.Ordinal);
        foreach(var parameter in routine.Parameters){
            var name=parameterNames[parameter.Name];
            identifiers.Add(name.TrimStart('@'));
            var type=ExpressionType(parameter.Type,collation);
            var value=$"({SqlTypeRules.ClrType(type)}){name}";
            if(type.Name=="date"){
                value=$"global::Seamless.Database.SqlServer.Functions.SqlTemporal.FromDateOnly({name})";
            }
            variables.Add(parameter.Name,new BoundLiteral(value,type));
        }
        var catalog=readerCatalog??new TranslationCatalog("","",collation??"SQL_Latin1_General_CP1_CI_AS",[]){KeepsDecimals=keepsDecimals};
        var binder=new SqlBinder(catalog,variables:variables,useDefaultSession:false);
        var emitter=new CSharpEmitter(){TextRules=catalog.TextRules};
        var scope=new BoundScope(null);
        var resultType=ExpressionType(routine.ReturnType!,collation);
        var statements=preceding?.ToArray()??[];
        if(HasFlow([..statements,new ScriptDom.ReturnStatement{Expression=expression}])){
            // T-SQL の変数は大文字と小文字を区別しないので、C# の名前も区別せずに重なりを避ける。
            var names=new HashSet<string>(["q",..identifiers],StringComparer.OrdinalIgnoreCase);
            emitter=new(){TextRules=catalog.TextRules,ReservedNames=names};
            var writer=new FlowWriter(routine,binder,emitter,variables,names,value=>Returned(value,names,plain:true));
            return Complete(writer.Write([..statements,new ScriptDom.ReturnStatement{Expression=expression}],parameterNames,collation));
        }
        var locals=new Dictionary<string,(string Name,SqlTypeDescriptor Type)>(StringComparer.Ordinal);
        var bodyPrefix=new StringBuilder();
        var nextLocal=0;
        foreach(var statement in statements){
            AppendStatement(statement,allowDeclaration:true);
        }
        void AppendStatement(ScriptDom.TSqlStatement statement,bool allowDeclaration){
            switch(statement){
                case ScriptDom.DeclareVariableStatement declaration when allowDeclaration:
                    foreach(var variable in declaration.Declarations){
                        var sqlName=variable.VariableName.Value;
                        if(variable.DataType is not ScriptDom.SqlDataTypeReference sqlType||variables.ContainsKey(sqlName)){
                            throw new Unsupported($"ローカル変数 {sqlName} の型または名前は未対応です。");
                        }
                        string name;
                        do{name="__seamlessLocal"+(++nextLocal).ToString(CultureInfo.InvariantCulture);}while(!identifiers.Add(name));
                        var type=binder.LocalVariableType(sqlType);
                        var value=variable.Value is null?"null":Assignment(variable.Value,type);
                        if(type.Name=="decimal"){
                            // 宣言時の NULL にも SQL の桁を残し、公開 C# だけから DECLARE を再生成できるようにする。
                            var (precision,scale)=SqlTypeRules.Shape(type);
                            value=FormattableString.Invariant($"global::Seamless.Database.SqlServer.Functions.SqlArithmetic.Fit({value},{precision},{scale})");
                        }
                        if(type.Name is "money" or "smallmoney"){
                            var small=type.Name=="smallmoney"?"true":"false";
                            value=$"global::Seamless.Database.SqlServer.Functions.ConversionFunctions.ToMoney({value},{small})";
                        }
                        var declarationType=value=="null"?SqlTypeRules.ClrType(type):"var";
                        bodyPrefix.Append(declarationType).Append(' ').Append(name).Append('=').Append(value).Append(';');
                        variables.Add(sqlName,new BoundLiteral(name,type));
                        locals.Add(sqlName,(name,type));
                    }
                    break;
                case ScriptDom.SetVariableStatement{AssignmentKind:ScriptDom.AssignmentKind.Equals,Expression:{} assigned} set when locals.TryGetValue(set.Variable.Name,out var local):
                    bodyPrefix.Append(local.Name).Append('=').Append(Assignment(assigned,local.Type)).Append(';');
                    break;
                case ScriptDom.IfStatement branch:{
                    var predicate=binder.BindBoolean(branch.Predicate,scope,aggregateAllowed:false);
                    bodyPrefix.Append("if(").Append(emitter.ConditionResult(predicate)).Append("){");
                    AppendStatement(branch.ThenStatement,allowDeclaration:false);
                    bodyPrefix.Append('}');
                    if(branch.ElseStatement is{} otherwise){
                        bodyPrefix.Append("else{");
                        AppendStatement(otherwise,allowDeclaration:false);
                        bodyPrefix.Append('}');
                    }
                    break;
                }
                case ScriptDom.BeginEndBlockStatement block:
                    foreach(var child in block.StatementList.Statements){AppendStatement(child,allowDeclaration:false);}
                    break;
                case ScriptDom.SelectStatement{Into:null,On:null,WithCtesAndXmlNamespaces:null,ComputeClauses.Count:0,OptimizerHints.Count:0,
                    QueryExpression:ScriptDom.QuerySpecification{UniqueRowFilter:ScriptDom.UniqueRowFilter.NotSpecified,WindowClause:null} select}
                    when readerCatalog is not null:
                    AppendSelectAssignment(select);
                    break;
                default:
                    throw new Unsupported($"関数本体の {statement.GetType().Name} は C# 変換に未対応です。");
            }
        }
        var result=Returned(expression,identifiers);
        return Complete(bodyPrefix+result);

        // 値を戻り値の型にして返す文。
        string Returned(ScriptDom.ScalarExpression value,HashSet<string> names,bool plain=false){
            var result=emitter.ScalarResult(Bind(value,resultType));
            if(plain&&routine.ReturnType!.IsNullable){
                result=Constant.Replace(result,"${value}");
                if(result=="null"){return "return null;";}
                if(routine.ReturnType.RuntimeType==typeof(Types.Bit)){
                    const string name="global::Seamless.Database.SqlServer.Types.Bit";
                    return result switch{
                        "true"=>$"return {name}.One;",
                        "false"=>$"return {name}.Zero;",
                        _=>$"return ({result}) switch{{true=>{name}.One,false=>{name}.Zero,null=>null}};"
                    };
                }
            }
            var output=routine.ReturnType!;
            if(output.RuntimeType==typeof(Types.Bit)){
                var bit="global::Seamless.Database.SqlServer.Types.Bit";
                if(!output.IsNullable){return $"if(({result}).Value){{return {bit}.One;}}return {bit}.Zero;";}
                var local="__seamlessResult";
                while(!names.Add(local)){local+="_";}
                return $"var {local}=({result});if(!{local}.HasValue){{return null;}}if({local}.Value){{return {bit}.One;}}return {bit}.Zero;";
            }
            if(output.IsNullable){return $"return {result};";}
            return resultType.Name is "xml"||SqlTypeRules.IsString(resultType)||SqlTypeRules.IsBinary(resultType)?$"return ({result})!;":$"return ({result}).Value;";
        }
        GeneratedRoutineImplementation Complete(string body){
            if(binder.Warnings.Count!=0){throw new Unsupported(binder.Warnings[0].Message);}
            if(nullOnNullInput){
                var nullable=routine.Parameters.Where(static parameter=>parameter.Type.IsNullable).Select(parameter=>parameterNames[parameter.Name]+" is null").ToArray();
                if(nullable.Length>0){
                    if(!routine.ReturnType!.IsNullable){throw new Unsupported("NULL を返す関数の戻り値メタデータが NULL 非許容です。");}
                    body=$"if({string.Join("||",nullable)}){{return null;}}{body}";
                }
            }
            return new(body,Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(definition))),ScalarExpressionProfile);
        }

        BoundExpression Bind(ScriptDom.ScalarExpression input,SqlTypeDescriptor target)=>
            binder.Convert(binder.BindScalar(input,scope,false),target,input,explicitConversion:true);
        string Assignment(ScriptDom.ScalarExpression input,SqlTypeDescriptor target){
            var value=emitter.ScalarValue(Bind(input,target));
            return $"({SqlTypeRules.ClrType(target)})({value})";
        }
        void AppendSelectAssignment(ScriptDom.QuerySpecification select){
            if(select.SelectElements.Count==0||select.SelectElements.Any(static item=>item is not ScriptDom.SelectSetVariable{AssignmentKind:ScriptDom.AssignmentKind.Equals})){
                throw new Unsupported("関数内の SELECT にはローカル変数への代入だけを指定してください。");
            }
            var assignments=select.SelectElements.Cast<ScriptDom.SelectSetVariable>().ToArray();
            var targets=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var destinations=assignments.Select(assignment=>{
                var target=assignment.Variable.Name;
                if(!targets.Add(target)||!locals.TryGetValue(target,out var destination)){
                    throw new Unsupported($"SELECT の代入先 {target} を一意なローカル変数として解決できません。");
                }
                return destination;
            }).ToArray();
            var reference=new AssignedVariableReference(targets);
            select.Accept(reference);
            if(reference.Found is{} name){throw new Unsupported($"SELECT 代入で代入先 {name} を参照する形は未対応です。");}
            BoundSelect query;
            select.SelectElements.Clear();
            try{
                foreach(var assignment in assignments){select.SelectElements.Add(new ScriptDom.SelectScalarExpression{Expression=assignment.Expression});}
                query=(BoundSelect)binder.BindQuery(select,null);
            }finally{
                select.SelectElements.Clear();
                foreach(var assignment in assignments){select.SelectElements.Add(assignment);}
            }
            for(var index=0;index<destinations.Length;index++){
                var column=query.SelectItems[index];
                query.SelectItems[index]=column with{
                    Expression=binder.Convert(column.Expression,destinations[index].Type,assignments[index].Expression,explicitConversion:true)
                };
            }
            string row;
            do{row="__seamlessValue"+(++nextLocal).ToString(CultureInfo.InvariantCulture);}while(!identifiers.Add(row));
            bodyPrefix.Append("foreach(var ").Append(row).Append(" in ").Append(emitter.ReadAssignmentRows(query)).Append("){");
            for(var index=0;index<destinations.Length;index++){
                bodyPrefix.Append(destinations[index].Name).Append('=').Append(row);
                if(destinations.Length>1){bodyPrefix.Append(".Item").Append((index+1).ToString(CultureInfo.InvariantCulture));}
                bodyPrefix.Append(';');
            }
            bodyPrefix.Append('}');
        }
    }

    private sealed class AssignedVariableReference(HashSet<string> names):ScriptDom.TSqlFragmentVisitor{
        internal string? Found{get;private set;}
        public override void ExplicitVisit(ScriptDom.VariableReference node){
            if(names.Contains(node.Name)){this.Found=node.Name;}
        }
        public override void ExplicitVisit(ScriptDom.SelectSetVariable node)=>node.Expression.Accept(this);
    }

    internal static SqlTypeDescriptor ExpressionType(DatabaseType type,string? collation){
        if(type.SqlTypeName is null||type.RuntimeType is not null&&type.RuntimeType!=typeof(Types.Bit)){
            throw new Unsupported($"SQL 型 {type.SqlTypeName??type.Kind.ToString()} の式変換は未対応です。");
        }
        var length=type.MaximumLength;
        if(type.SourceMaximumLength==-1){length=-1;}
        var result=SqlTypeDescriptor.Of(type.SqlTypeName,length,type.Precision,type.Scale,type.Collation??collation);
        if(!SqlTypeRules.IsString(result)){result=result with{Collation=null};}
        _=SqlTypeRules.ClrType(result);
        return result;
    }

    private static GeneratedRoutineImplementation CompileNativeStatus(RoutineCatalog routine,IList<ScriptDom.TSqlStatement> statements){
        if(routine.Parameters is not [{Type:{Kind:DatabaseTypeKind.Byte,RuntimeType:null,SqlTypeName:"tinyint"}} parameter]||
            routine.ReturnType is not {Kind:DatabaseTypeKind.String,RuntimeType:null,SqlTypeName:"nvarchar",MaximumLength:>=1 and <=4000} result||
            statements.Count is <2 or >257||statements[^1] is not ScriptDom.ReturnStatement{Expression:ScriptDom.StringLiteral fallback}){
            throw new Unsupported("ネイティブ関数には tinyint 1引数と文字列を返す条件分岐が必要です。");
        }
        var size=result.MaximumLength!.Value;
        var parameterName=CSharpDatabaseGenerator.RoutineParameterNames(routine)[parameter.Name];
        var body=new StringBuilder("return ").Append(parameterName).Append(" switch{");
        var seen=new HashSet<byte>();
        foreach(var statement in statements.Take(statements.Count-1)){
            if(statement is not ScriptDom.IfStatement{ElseStatement:null,Predicate:ScriptDom.BooleanComparisonExpression{
                    ComparisonType:ScriptDom.BooleanComparisonType.Equals,FirstExpression:ScriptDom.VariableReference variable,
                    SecondExpression:ScriptDom.IntegerLiteral number},ThenStatement:ScriptDom.ReturnStatement{Expression:ScriptDom.StringLiteral value}}||
                !variable.Name.Equals(parameter.Name,StringComparison.OrdinalIgnoreCase)||
                !byte.TryParse(number.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var key)||!seen.Add(key)){
                throw new Unsupported("ネイティブ関数の条件分岐には一意な tinyint の比較値が必要です。");
            }
            body.Append(key.ToString(CultureInfo.InvariantCulture)).Append("=>").Append(ConvertReturn(value)).Append(',');
        }
        body.Append("_=>").Append(ConvertReturn(fallback)).Append("};");
        return new(body.ToString(),Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(routine.Definition!))),CompilerProfile);

        string ConvertReturn(ScriptDom.StringLiteral literal){
            CheckString(literal.Value,literal.IsNational,int.MaxValue);
            return JsonSerializer.Serialize(literal.Value[..Math.Min(size,literal.Value.Length)]);
        }
    }

    private static GeneratedRoutineImplementation CompileNativePadding(RoutineCatalog routine,IList<ScriptDom.TSqlStatement> statements){
        if(routine.Parameters is not [{Type:{Kind:DatabaseTypeKind.Int32,RuntimeType:null,SqlTypeName:"int"}} parameter]||
            routine.ReturnType is not {Kind:DatabaseTypeKind.String,RuntimeType:null,SqlTypeName:"varchar",MaximumLength:8}||
            statements is not [
                ScriptDom.DeclareVariableStatement{Declarations:[{VariableName.Value:"@ReturnValue",Value:null,
                    DataType:ScriptDom.SqlDataTypeReference{SqlDataTypeOption:ScriptDom.SqlDataTypeOption.VarChar,Parameters:[ScriptDom.IntegerLiteral{Value:"8"}]}}]},
                ScriptDom.SetVariableStatement{Variable.Name:"@ReturnValue",AssignmentKind:ScriptDom.AssignmentKind.Equals,
                    Expression:ScriptDom.ConvertCall{Style:null,DataType:ScriptDom.SqlDataTypeReference{
                        SqlDataTypeOption:ScriptDom.SqlDataTypeOption.VarChar,Parameters:[ScriptDom.IntegerLiteral{Value:"8"}]},
                        Parameter:ScriptDom.VariableReference input}},
                ScriptDom.DeclareVariableStatement{Declarations:[
                    {VariableName.Value:"@i",Value:ScriptDom.IntegerLiteral{Value:"0"},DataType:ScriptDom.SqlDataTypeReference{SqlDataTypeOption:ScriptDom.SqlDataTypeOption.Int}},
                    {VariableName.Value:"@count",DataType:ScriptDom.SqlDataTypeReference{SqlDataTypeOption:ScriptDom.SqlDataTypeOption.Int},
                        Value:ScriptDom.BinaryExpression{BinaryExpressionType:ScriptDom.BinaryExpressionType.Subtract,
                            FirstExpression:ScriptDom.IntegerLiteral{Value:"8"},SecondExpression:ScriptDom.FunctionCall{
                                CallTarget:null,FunctionName.Value:var length,Parameters:[ScriptDom.VariableReference{Name:"@ReturnValue"}]}}}]},
                ScriptDom.WhileStatement{Predicate:ScriptDom.BooleanComparisonExpression{ComparisonType:ScriptDom.BooleanComparisonType.LessThan,
                    FirstExpression:ScriptDom.VariableReference{Name:"@i"},SecondExpression:ScriptDom.VariableReference{Name:"@count"}},
                    Statement:ScriptDom.BeginEndBlockStatement{StatementList.Statements:[
                        ScriptDom.SetVariableStatement{Variable.Name:"@ReturnValue",AssignmentKind:ScriptDom.AssignmentKind.Equals,
                            Expression:ScriptDom.BinaryExpression{BinaryExpressionType:ScriptDom.BinaryExpressionType.Add,
                                FirstExpression:ScriptDom.StringLiteral{IsNational:false,Value:"0"},
                                SecondExpression:ScriptDom.VariableReference{Name:"@ReturnValue"}}},
                        ScriptDom.SetVariableStatement{Variable.Name:"@i",AssignmentKind:ScriptDom.AssignmentKind.AddEquals,
                            Expression:ScriptDom.IntegerLiteral{Value:"1"}}]}},
                ScriptDom.ReturnStatement{Expression:ScriptDom.ParenthesisExpression{Expression:ScriptDom.VariableReference{Name:"@ReturnValue"}}}
            ]||input.Name!=parameter.Name||!length.Equals("LEN",StringComparison.OrdinalIgnoreCase)){
            throw new Unsupported("ネイティブ関数のゼロ埋めループは、長さ8の整数文字列を処理する形に対応します。");
        }
        var argument=CSharpDatabaseGenerator.RoutineParameterNames(routine)[parameter.Name];
        const string functions="global::Seamless.Database.SqlServer.Functions.";
        var body=$"var converted={functions}ConversionFunctions.IntegerToString({argument},8);"
            +$"return {functions}StringFunctions.Substring({functions}SqlArithmetic.Concat(\"00000000\",converted),"
            +$"{functions}SqlArithmetic.Add({functions}StringFunctions.Len(converted),1),8);";
        return new(body,Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(routine.Definition!))),ScalarExpressionProfile);
    }

    private static GeneratedRoutineImplementation CompileCase(RoutineCatalog routine){
        var parameter=routine.Parameters[0];var returnType=routine.ReturnType;var definition=routine.Definition;
        if(string.IsNullOrWhiteSpace(definition)||definition.Length>1048576||definition.Contains('\\')){throw new Unsupported("Definition missing, too long, or contains an unsupported backslash.");}
        for(var index=0;index<definition.Length;index++){if(definition[index]=='\r'&&(index+1==definition.Length||definition[index+1]!='\n')){throw new Unsupported("Lone CR is unsupported in the routine definition.");}}
        if(parameter.IsOutput||parameter.IsTableValued||parameter.Type.Kind!=DatabaseTypeKind.Byte||parameter.Type.RuntimeType is not null||!string.Equals(parameter.Type.SqlTypeName,"tinyint",StringComparison.OrdinalIgnoreCase)){throw new Unsupported("Expected tinyint parameter metadata.");}
        if(returnType is null||returnType.Kind!=DatabaseTypeKind.String||returnType.RuntimeType is not null||!string.Equals(returnType.SqlTypeName,"nvarchar",StringComparison.OrdinalIgnoreCase)||returnType.MaximumLength is not int length||length is <1 or >4000){throw new Unsupported("Expected bounded nvarchar return metadata.");}
        if(parameter.Name.Length<2||parameter.Name[0]!='@'||!IsIdentifier(parameter.Name[1..])){throw new Unsupported("Unsupported parameter identifier.");}
        var tokens=new Tokenizer().Tokenize(definition.AsSpan(),new MsSqlDialect()).Where(static token=>token is not Whitespace).ToArray();
        var reader=new Reader(tokens);
        reader.Keyword("CREATE");reader.Keyword("FUNCTION");
        reader.Identifier(routine.SchemaName);reader.Punctuation<Period>();reader.Identifier(routine.Name);
        reader.Punctuation<LeftParen>();reader.Identifier(parameter.Name);reader.Identifier("tinyint");reader.Punctuation<RightParen>();
        reader.Keyword("RETURNS");reader.Identifier("nvarchar");reader.Punctuation<LeftParen>();reader.Number(length);reader.Punctuation<RightParen>();
        reader.Keyword("AS");reader.Keyword("BEGIN");reader.Keyword("DECLARE");
        var local=reader.Variable();if(string.Equals(local,parameter.Name,StringComparison.OrdinalIgnoreCase)){throw new Unsupported("Local variable conflicts with parameter.");}reader.Identifier("nvarchar");reader.Punctuation<LeftParen>();reader.Number(length);reader.Punctuation<RightParen>();reader.Optional<SemiColon>();
        reader.Keyword("SET");reader.Identifier(local);reader.Punctuation<Equal>();reader.Keyword("CASE");reader.Identifier(parameter.Name);
        var expression=new StringBuilder("SELECT CASE ").Append(parameter.Name);
        var arms=0;
        while(reader.TryKeyword("WHEN")){
            var value=reader.ByteNumber();reader.Keyword("THEN");var text=reader.StringLiteral();
            CheckString(text.Value,text.National,length);
            expression.Append(" WHEN ").Append(value.ToString(CultureInfo.InvariantCulture)).Append(" THEN ");AppendSqlString(expression,text.Value,text.National);arms++;
        }
        if(arms==0||arms>256){throw new Unsupported("Expected 1 to 256 CASE arms.");}
        reader.Keyword("ELSE");var fallback=reader.StringLiteral();CheckString(fallback.Value,fallback.National,length);
        expression.Append(" ELSE ");AppendSqlString(expression,fallback.Value,fallback.National);reader.Keyword("END");expression.Append(" END");reader.Optional<SemiColon>();
        reader.Keyword("RETURN");reader.Identifier(local);reader.Optional<SemiColon>();reader.Keyword("END");reader.Optional<SemiColon>();reader.End();
        var parsed=new SqlQueryParser().Parse(expression.ToString().AsSpan(),new MsSqlDialect());
        if(parsed.Count!=1||parsed[0] is not Statement.Select statement||statement.Query.Body is not SetExpression.SelectExpression body||body.Select.Projection.Count!=1||body.Select.Projection[0] is not SelectItem.UnnamedExpression projection||projection.Expression is not Expression.Case choice||choice.Operand is not Expression.Identifier operand||operand.Ident.Value!=parameter.Name||choice.Conditions.Count!=arms||choice.Results.Count!=arms||choice.ElseResult is null){throw new Unsupported("Unexpected CASE AST.");}
        var parameterName=CSharpDatabaseGenerator.RoutineParameterNames(routine)[parameter.Name];
        var result=new StringBuilder("return @").Append(parameterName.TrimStart('@')).Append(" switch {");
        var seen=new HashSet<int>();
        for(var i=0;i<arms;i++){
            if(choice.Conditions[i] is not Expression.LiteralValue{Value:Value.Number number}||number.Long||!byte.TryParse(number.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var key)||!seen.Add(key)){throw new Unsupported("Unsupported or duplicate CASE key.");}
            result.Append(key.ToString(CultureInfo.InvariantCulture)).Append("=>").Append(CSharpString(choice.Results[i],length)).Append(',');
        }
        result.Append("_=>").Append(CSharpString(choice.ElseResult,length)).Append("};");
        return new(result.ToString(),Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(definition))),CompilerProfile);
    }
    private static string CSharpString(Expression expression,int length){
        if(expression is not Expression.LiteralValue literal){throw new Unsupported("CASE results must be strings.");}
        string value;bool national;
        switch(literal.Value){case Value.NationalStringLiteral n:value=n.Value;national=true;break;case Value.SingleQuotedString s:value=s.Value;national=false;break;default:throw new Unsupported("CASE results must be string literals.");}
        CheckString(value,national,length);return JsonSerializer.Serialize(value);
    }
    private static void CheckString(string value,bool national,int length){
        if(value.Length>length||value.Any(char.IsSurrogate)||(!national&&value.Any(static c=>c>127))){throw new Unsupported("CASE string exceeds supported encoding or length.");}
    }
    private static void AppendSqlString(StringBuilder builder,string text,bool national){if(national){builder.Append('N');}builder.Append('\'').Append(text.Replace("'","''",StringComparison.Ordinal)).Append('\'');}
    private static bool IsIdentifier(string name){return name.Length>0&&(char.IsAsciiLetter(name[0])||name[0]=='_')&&name.All(static c=>char.IsAsciiLetterOrDigit(c)||c=='_');}
    private sealed class Unsupported(string message):Exception(message);
    private sealed class FullTextVisitor:ScriptDom.TSqlFragmentVisitor{
        internal readonly SortedSet<string> Names=new(StringComparer.Ordinal);
        public override void ExplicitVisit(ScriptDom.FullTextTableReference node){
            switch(node.FullTextFunctionType){
                case ScriptDom.FullTextFunctionType.Contains:this.Names.Add("CONTAINSTABLE");break;
                case ScriptDom.FullTextFunctionType.FreeText:this.Names.Add("FREETEXTTABLE");break;
            }
            base.ExplicitVisit(node);
        }
    }
    private sealed class Reader(Token[]tokens){
        private int position;
        public void End(){if(this.position!=tokens.Length){throw new Unsupported("Unexpected trailing token.");}}
        public bool TryKeyword(string value){if(this.position<tokens.Length&&tokens[this.position] is Word word&&word.QuoteStyle is null&&string.Equals(word.Value,value,StringComparison.OrdinalIgnoreCase)){this.position++;return true;}return false;}
        public void Keyword(string value){if(!this.TryKeyword(value)){throw new Unsupported("Expected "+value+".");}}
        public void Identifier(string value){if(this.position>=tokens.Length||tokens[this.position] is not Word word||word.QuoteStyle is not(null or '[')||!string.Equals(word.Value,value,StringComparison.Ordinal)){throw new Unsupported("Unexpected identifier: "+value);}this.position++;}
        public string Variable(){if(this.position>=tokens.Length||tokens[this.position] is not Word word||word.QuoteStyle is not null||word.Value.Length<2||word.Value[0]!='@'||!IsIdentifier(word.Value[1..])){throw new Unsupported("Expected local variable.");}this.position++;return word.Value;}
        public void Punctuation<T>()where T:Token{if(this.position>=tokens.Length||tokens[this.position] is not T){throw new Unsupported("Expected "+typeof(T).Name+".");}this.position++;}
        public void Optional<T>()where T:Token{if(this.position<tokens.Length&&tokens[this.position] is T){this.position++;}}
        public void Number(int expected){if(this.position>=tokens.Length||tokens[this.position] is not Number n||n.Long||!int.TryParse(n.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var value)||value!=expected){throw new Unsupported("Unexpected numeric declaration.");}this.position++;}
        public byte ByteNumber(){if(this.position>=tokens.Length||tokens[this.position] is not Number n||n.Long||!byte.TryParse(n.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var value)){throw new Unsupported("Expected tinyint CASE key.");}this.position++;return value;}
        public (string Value,bool National)StringLiteral(){if(this.position>=tokens.Length){throw new Unsupported("Expected string literal.");}var token=tokens[this.position++];if(token is NationalStringLiteral n){return(n.Value,true);}if(token is SingleQuotedString s){return(s.Value,false);}throw new Unsupported("Expected string literal.");}
    }
}
