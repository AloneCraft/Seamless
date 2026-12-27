using Shared.Database.Generation;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;
using Seamless.Database.SqlServer.Functions;

namespace Seamless.Database.Compilation;

/// <summary>
/// 文を1つずつ実行する手続き(<see cref="IProcedureExecution"/> を受け取るもの)の本体を読み解く。
/// 元の SQL の記録は使わず、C# の文と、呼んでいる関数とその引数だけから文の並びを作る。
/// </summary>
public sealed partial class NativeDatabaseCompiler{
    private sealed partial class Binding{
        private const string FunctionSpace="Seamless.Database.SqlServer.Functions.";
        private const string EnumerableType="System.Linq.Enumerable";
        // 本体を読んでいる手続きの、文の窓口の引数。null なら、ほかの種類の本体を読んでいる。
        private IParameterSymbol? procedureWindow;
        private readonly Dictionary<string,string> variableTypes=new(StringComparer.OrdinalIgnoreCase);
        // OUTPUT 引数の値を持つ変数と、その引数。
        private readonly Dictionary<ISymbol,IParameterSymbol> outputCopies=new(SymbolEqualityComparer.Default);
        // 変数へ入れる行と、その行の値を求める式。
        private readonly Dictionary<ISymbol,ImmutableArray<NativeExpression>> assignedRows=new(SymbolEqualityComparer.Default);

        // C# のメソッドから SQL の関数名を引く。名前が2つあるときは、メソッドの名前に近い方を使う。
        private static readonly FrozenDictionary<string,string> functionNames=SqlFunctionCatalog.Names
            .SelectMany(static name=>SqlFunctionCatalog.Find(name).Select(method=>(Method:method.DeclaringType!.FullName+"."+method.Name,Same:Plain(name)==Plain(method.Name),Name:name)))
            .GroupBy(static item=>item.Method,StringComparer.Ordinal)
            .ToFrozenDictionary(static group=>group.Key,static group=>group.OrderByDescending(static item=>item.Same).ThenBy(static item=>item.Name,StringComparer.Ordinal).First().Name,StringComparer.Ordinal);
        private static string Plain(string name)=>name.Replace("_","",StringComparison.Ordinal).ToUpperInvariant();

        internal (ImmutableArray<NativeParameter> Parameters,ImmutableArray<NativeScalarStatement> Statements,bool Owner) StatementProcedure(MethodDeclarationSyntax declaration,IMethodSymbol method){
            if(method.ReturnType.SpecialType!=SpecialType.System_Int32||declaration.Body is not{} body){throw Unexpected(declaration);}
            this.procedureWindow=method.Parameters[1];
            try{
                var statements=body.Statements.ToList();
                var owner=statements.FirstOrDefault() is{} first&&this.WindowCall(first)?.Name=="RunAsOwner";
                if(owner){statements.RemoveAt(0);}
                var inputs=method.Parameters.Skip(2).ToArray();
                if(inputs.Any(static parameter=>parameter.RefKind is not(RefKind.None or RefKind.Ref)||parameter.IsParams)){throw Unexpected(declaration.ParameterList);}
                var tables=inputs.ToDictionary(static parameter=>parameter,parameter=>this.TableParameter(parameter,declaration),(IEqualityComparer<IParameterSymbol>)SymbolEqualityComparer.Default);
                var types=inputs.ToDictionary(static parameter=>parameter,parameter=>tables[parameter] is{} table?table.SqlName+" READONLY":this.DefaultType(parameter),(IEqualityComparer<IParameterSymbol>)SymbolEqualityComparer.Default);
                // 引数を長さや桁へ合わせる文と、OUTPUT 引数を写す文から、引数の SQL の型を決める。
                var remaining=new List<StatementSyntax>();
                foreach(var statement in statements){
                    if(this.ParameterShape(statement) is{} shape){
                        types[shape.Parameter]=shape.Type??types[shape.Parameter];
                        if(shape.Copy is not null){
                            this.outputCopies.Add(shape.Copy,shape.Parameter);
                            this.scalarLocals.Add(shape.Copy,new NativeParameterExpression(shape.Parameter.Name));
                        }
                        continue;
                    }
                    remaining.Add(statement);
                }
                var parameters=inputs.Select(parameter=>{
                    var type=types[parameter]??throw Unexpected(declaration.ParameterList);
                    if(tables[parameter] is null&&!this.variableTypes.TryAdd(parameter.Name,type)){throw Unexpected(declaration.ParameterList);}
                    if(parameter.RefKind==RefKind.Ref&&!this.outputCopies.ContainsValue(parameter)){throw Unexpected(declaration.ParameterList);}
                    return new NativeParameter(parameter.Name,TypeName(parameter.Type),IsNullable(parameter.Type,parameter.NullableAnnotation)){
                        SqlServerType=type,SqlServerName="@"+parameter.Name,IsOutput=parameter.RefKind==RefKind.Ref,DefaultValue=DefaultOf(parameter),TableType=tables[parameter]
                    };
                }).ToImmutableArray();
                var read=this.Statements(remaining,top:true);
                // 手続きの最後の「値なしで終わる」は、書かなくても同じ。
                if(read.LastOrDefault() is NativeProcedureExit{Value:null}){read=read.RemoveAt(read.Length-1);}
                return(parameters,read,owner);
            }finally{
                this.procedureWindow=null;
                this.variableTypes.Clear();
                this.outputCopies.Clear();
                this.scalarLocals.Clear();
                this.workTables.Clear();
            }
        }

        // ---- スカラー関数の文 ----
        // 文の並びのまま読むスカラー関数の本体を読んでいるか。
        private bool readsScalar;
        /// <summary>スカラー関数の本体を、1つの式として読む。できなければ、文の並びのまま読む。</summary>
        internal NativeExpression ScalarBodyOrProgram(MethodDeclarationSyntax method,ImmutableArray<NativeParameter> parameters,out ImmutableArray<NativeScalarStatement> program,out bool executeAsOwner){
            try{return this.ScalarBody(method,out program,out executeAsOwner);}
            catch(Unsupported error)when(IsScalarProgram(method)){
                try{return this.ScalarProgram(method,parameters,out program,out executeAsOwner);}
                catch(Unsupported other)when(other.Message!=error.Message){throw new Unsupported(error.Code,error.Message+" "+other.Message,error.Node);}
            }
        }
        /// <summary>途中で値を返すか、分岐かくり返しのあるスカラー関数か。1つの式にまとめられなくても、文の並びのまま読める。</summary>
        private static bool IsScalarProgram(MethodDeclarationSyntax method)=>method.Body is{Statements:var statements}&&statements.SkipLast(1).Any(static statement=>
            statement.DescendantNodesAndSelf(static node=>node is not LambdaExpressionSyntax).Any(static node=>node is ReturnStatementSyntax or IfStatementSyntax or WhileStatementSyntax));
        /// <summary>途中で値を返すか、分岐かくり返しのあるスカラー関数の本体を読む。最後の RETURN の値を返し、その前の文を program へ入れる。</summary>
        internal NativeExpression ScalarProgram(MethodDeclarationSyntax method,ImmutableArray<NativeParameter> parameters,out ImmutableArray<NativeScalarStatement> program,out bool executeAsOwner){
            var statements=method.Body!.Statements;
            executeAsOwner=this.IsOwnerGuard(statements[0]);
            // 手続きの式と文の読み方を使う。窓口は無いので、本体に出てくることのない引数を、窓口の代わりに置く。
            this.procedureWindow=compilation.GetSpecialType(SpecialType.System_Object).GetMembers(nameof(ReferenceEquals)).OfType<IMethodSymbol>().First().Parameters[0];
            this.readsScalar=true;
            try{
                foreach(var parameter in parameters){this.variableTypes.Add(parameter.Name,parameter.SqlServerType??throw Unexpected(method.ParameterList));}
                var read=this.Statements(executeAsOwner?statements.Skip(1):statements,top:true);
                if(read.LastOrDefault() is not NativeScalarReturn{Value:var result}){throw new Unsupported("NATIVE_SQL_FUNCTION","スカラー関数には末尾の戻り値が必要です。",method);}
                program=read.RemoveAt(read.Length-1);
                return result;
            }finally{
                this.procedureWindow=null;
                this.readsScalar=false;
                this.variableTypes.Clear();
                this.scalarLocals.Clear();
                this.workTables.Clear();
            }
        }
        // bit を返す式。0と1の値か、真偽の値を0と1と NULL に置き換える switch。
        private NativeExpression? BitValue(ExpressionSyntax value)=>value switch{
            MemberAccessExpressionSyntax when this.BitName(value) is{} name=>new NativeSqlConversion("bit",new NativeConstantExpression(name=="One"?1:0)),
            SwitchExpressionSyntax{Arms:[{WhenClause:null,Pattern:ConstantPatternSyntax{Expression.RawKind:(int)SyntaxKind.TrueLiteralExpression}} one,
                {WhenClause:null,Pattern:ConstantPatternSyntax{Expression.RawKind:(int)SyntaxKind.FalseLiteralExpression}} zero,
                {WhenClause:null,Pattern:ConstantPatternSyntax{Expression.RawKind:(int)SyntaxKind.NullLiteralExpression},Expression.RawKind:(int)SyntaxKind.NullLiteralExpression}]} choice
                when this.BitName(one.Expression)=="One"&&this.BitName(zero.Expression)=="Zero"=>this.Expression(choice.GoverningExpression),
            _=>null
        };
        private string? BitName(ExpressionSyntax value)=>this.Symbol(value) is IPropertySymbol{IsStatic:true,Name:"One" or "Zero"} member
            &&member.ContainingType.ToDisplayString()=="Seamless.Database.SqlServer.Types.Bit"?member.Name:null;
        private static Unsupported Unexpected(SyntaxNode node)=>new("NATIVE_SQL_PROCEDURE","手続きのこの文または式は、SQL に戻せません。",node);
        private object? ConstantOf(ExpressionSyntax value)=>this.Model(value).GetConstantValue(value,cancellationToken).Value;
        private string TextOf(ExpressionSyntax value)=>this.ConstantOf(value) as string??throw Unexpected(value);
        private int NumberOf(ExpressionSyntax value)=>this.ConstantOf(value) switch{int number=>number,byte number=>number,short number=>number,_=>throw Unexpected(value)};
        private static bool IsVariableFunction(IMethodSymbol method)=>method.ContainingType.ToDisplayString()==FunctionSpace+"SqlVariable";

        // 窓口のメソッドの呼び出しなら、その名前と引数。
        private (string Name,SeparatedSyntaxList<ArgumentSyntax> Arguments,IMethodSymbol Method)? WindowCall(SyntaxNode node){
            if(node is ExpressionStatementSyntax statement){node=statement.Expression;}
            return node is InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax access} call
                &&SymbolEqualityComparer.Default.Equals(this.Symbol(access.Expression),this.procedureWindow)&&this.Symbol(call) is IMethodSymbol method
                ?(method.Name,call.ArgumentList.Arguments,method):null;
        }
        private bool IsWindowMember(ExpressionSyntax value,string name)=>value is MemberAccessExpressionSyntax access&&access.Name.Identifier.ValueText==name
            &&SymbolEqualityComparer.Default.Equals(this.Symbol(access.Expression),this.procedureWindow);

        // 引数 = SqlVariable.X(引数,…); か、型 写し = SqlVariable.X(引数,…); か、型 写し = 引数;
        private (IParameterSymbol Parameter,string? Type,ILocalSymbol? Copy)? ParameterShape(StatementSyntax statement){
            ExpressionSyntax value;
            ILocalSymbol? copy=null;
            IParameterSymbol? target=null;
            switch(statement){
                case ExpressionStatementSyntax{Expression:AssignmentExpressionSyntax{RawKind:(int)SyntaxKind.SimpleAssignmentExpression} assignment}
                    when this.Symbol(assignment.Left) is IParameterSymbol{RefKind:RefKind.None} parameter:
                    (target,value)=(parameter,assignment.Right);
                    break;
                case LocalDeclarationStatementSyntax{Declaration.Variables:[{Initializer.Value:{} initial} variable]}:
                    copy=(ILocalSymbol)this.Model(variable).GetDeclaredSymbol(variable,cancellationToken)!;
                    value=initial;
                    break;
                default:return null;
            }
            string? type=null;
            if(value is InvocationExpressionSyntax{ArgumentList.Arguments:[var input,..]} call&&this.Symbol(call) is IMethodSymbol method&&IsVariableFunction(method)){
                type=this.VariableType(call,method);
                value=input.Expression;
            }
            if(value is not IdentifierNameSyntax||this.Symbol(value) is not IParameterSymbol source||source.Ordinal<2){return null;}
            if(copy is null){return type is not null&&SymbolEqualityComparer.Default.Equals(source,target)?(source,type,null):null;}
            return source.RefKind==RefKind.Ref?(source,type,copy):null;
        }

        /// <summary>変数の値を合わせる関数の名前と引数から、SQL の型を作る。</summary>
        private string VariableType(InvocationExpressionSyntax call,IMethodSymbol method){
            var arguments=call.ArgumentList.Arguments;
            return method.Name switch{
                "NVarChar" or "VarChar" or "NChar" or "Char" or "VarBinary" or "Binary"=>Sized(method.Name.ToLowerInvariant(),this.NumberOf(arguments[1].Expression)),
                "Decimal"=>FormattableString.Invariant($"decimal({this.NumberOf(arguments[1].Expression)},{this.NumberOf(arguments[2].Expression)})"),
                "DateTime2" or "Time"=>FormattableString.Invariant($"{method.Name.ToLowerInvariant()}({this.NumberOf(arguments[1].Expression)})"),
                "Xml" or "Money" or "SmallMoney" or "DateTime" or "SmallDateTime"=>method.Name.ToLowerInvariant(),
                _=>throw Unexpected(call)
            };
        }
        private static string Sized(string name,int length)=>name+(length<0?"(max)":FormattableString.Invariant($"({length})"));
        private string? DefaultType(IParameterSymbol parameter)=>this.DefaultType(parameter.Type);
        // 長さや桁を合わせる関数を通さない変数は、C# の型だけで SQL の型が決まる。
        private string? DefaultType(ITypeSymbol type)=>TypeName(type) switch{
            "System.String"=>"nvarchar(max)",
            "System.Byte[]"=>"varbinary(max)",
            "System.Object"=>"sql_variant",
            "System.Guid"=>"uniqueidentifier",
            "System.Double"=>"float",
            "System.Single"=>"real",
            "System.Boolean"=>"bit",
            "System.TimeOnly"=>"time",
            "System.DateTimeOffset"=>"datetimeoffset",
            "Microsoft.SqlServer.Types.SqlHierarchyId"=>"hierarchyid",
            "Microsoft.SqlServer.Types.SqlGeometry"=>"geometry",
            "Microsoft.SqlServer.Types.SqlGeography"=>"geography",
            "System.Decimal" or "System.DateTime"=>null,
            var name=>SqlRoutineSignatures.ScalarSqlType(name)
        };
        private static NativeConstantExpression? DefaultOf(IParameterSymbol parameter){
            if(parameter.HasExplicitDefaultValue){return new(parameter.ExplicitDefaultValue);}
            var attribute=parameter.GetAttributes().FirstOrDefault(static item=>item.AttributeClass?.ToDisplayString()=="System.ComponentModel.DefaultValueAttribute");
            var type=TypeName(UnwrapNullable(parameter.Type));
            return attribute?.ConstructorArguments switch{
                null=>null,
                [{Value:string bytes}] when type=="System.Byte[]"&&bytes.All(char.IsAsciiHexDigit)=>new(Convert.FromHexString(bytes.Length%2==0?bytes:"0"+bytes)),
                [{Value:string number}] when type=="System.Decimal"&&decimal.TryParse(number,NumberStyles.Number,CultureInfo.InvariantCulture,out var value)=>new(value),
                [{Kind:not TypedConstantKind.Array} value]=>new(value.Value),
                _=>throw new Unsupported("NATIVE_SQL_PROCEDURE","引数の既定値を SQL に戻せません。",parameter.DeclaringSyntaxReferences[0].GetSyntax())
            };
        }

        // ---- 文 ----
        private ImmutableArray<NativeScalarStatement> Statements(IEnumerable<StatementSyntax> statements,bool top=false){
            var result=ImmutableArray.CreateBuilder<NativeScalarStatement>();
            var list=statements.ToArray();
            for(var index=0;index<list.Length;){
                var length=this.GroupLength(list,index);
                if(length==1){this.Statement(list[index],top,result);}
                else{this.Group(list.AsSpan(index,length).ToArray(),result);}
                index+=length;
            }
            return result.ToImmutable();
        }
        private ImmutableArray<NativeScalarStatement> Body(StatementSyntax statement)=>
            // SyntaxList へ入れ直すと、文が元のソースから切り離される。配列に入れる。
            this.Statements(statement is BlockSyntax block?block.Statements:(IEnumerable<StatementSyntax>)new[]{statement});

        private void Statement(StatementSyntax statement,bool top,ImmutableArray<NativeScalarStatement>.Builder result){
            switch(statement){
                case EmptyStatementSyntax:return;
                case BlockSyntax block:
                    result.AddRange(this.Statements(block.Statements));
                    return;
                case LocalDeclarationStatementSyntax{UsingKeyword.RawKind:0,Declaration.Variables:var variables}:
                    foreach(var variable in variables){
                        if(this.WorkTable(variable) is{} work){result.Add(work);}
                        else{this.Declare(variable,top,result);}
                    }
                    return;
                case IfStatementSyntax branch:
                    result.Add(new NativeScalarIf(this.Predicate(branch.Condition,result),this.Body(branch.Statement),branch.Else is{} other?this.Body(other.Statement):[]));
                    return;
                case ForEachStatementSyntax loop:this.Cursor(loop,result);return;
                case WhileStatementSyntax loop:
                    result.Add(new NativeProcedureWhile(this.Predicate(loop.Condition,result),this.Body(loop.Statement)));
                    return;
                case BreakStatementSyntax:result.Add(new NativeProcedureLoopExit(false));return;
                case ContinueStatementSyntax:result.Add(new NativeProcedureLoopExit(true));return;
                case ReturnStatementSyntax{Expression:{} returned} when this.readsScalar:
                    result.Add(new NativeScalarReturn(this.BitValue(returned)??this.Expression(returned)));
                    return;
                case ReturnStatementSyntax{Expression:{} value}:
                    result.Add(this.Reading(()=>new NativeProcedureExit(this.IsWindowMember(value,"ReturnStatus")?null:this.WithoutFallback(value)),result));
                    return;
                case TryStatementSyntax guarded:result.Add(this.Try(guarded));return;
                case ExpressionStatementSyntax{Expression:AssignmentExpressionSyntax{RawKind:(int)SyntaxKind.SimpleAssignmentExpression} assignment}:
                    // OUTPUT 引数へ書き戻す文は、SQL では要らない。
                    if(this.Symbol(assignment.Right) is ILocalSymbol copy&&this.outputCopies.TryGetValue(copy,out var output)
                        &&SymbolEqualityComparer.Default.Equals(output,this.Symbol(assignment.Left))){return;}
                    result.Add(this.Reading(()=>this.Assignment(assignment),result));
                    return;
                case ExpressionStatementSyntax{Expression:InvocationExpressionSyntax call} when this.MergeCalls(call) is{} merge:{
                    // 読む表の目印より先に置く。MERGE を書けない製品は、MERGE を理由にして断る。
                    var written=result.Count;
                    result.Insert(written,this.Reading(()=>this.Merge(this.Read(this.WrittenTable(merge[0].Arguments)),merge),result));
                    return;
                }
                case ExpressionStatementSyntax{Expression:InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax{Name.Identifier.ValueText:"AllowExplicitIdentity",Expression:var numbered},ArgumentList.Arguments:[var allowed]}} when this.WorkOf(numbered) is{} work:
                    result.Add(new NativeProcedureExplicitNumbers(work.Schema,work.Name,this.ConstantOf(allowed.Expression) is bool on?on:throw Unexpected(allowed)));
                    return;
                case ExpressionStatementSyntax{Expression:InvocationExpressionSyntax call} when this.WindowCall(call) is{} window:
                    if(window.Name is "Complete" or "CompleteWrite"){
                        if(window.Arguments is [{Expression:InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax{Expression:var receiver}} written}]&&(this.WorkOf(receiver)??this.WorkMerge(written)?.Table) is{} work){
                            NativeProcedureInsertRows? rows=null;
                            var operation=this.Reading(()=>{
                                var read=this.WorkOperation(work,written);
                                // 行数を知らせないのは TRUNCATE TABLE だけ。
                                if(read is NativeProcedureTruncate!=(window.Name=="Complete")){throw Unexpected(written);}
                                rows=read as NativeProcedureInsertRows;
                                return read;
                            },result);
                            if(rows is{Rows.Source.RecursiveCte:{} inserted}){result.Add(new NativeProcedureWith(inserted));}
                            result.Add(operation);
                        }
                    }else{
                        NativeScalarStatement? read=null;
                        var placed=this.Reading(()=>read=this.Operation(call),result);
                        var operation=read!;
                        if(operation is NativeProcedureResult{Rows.Source.RecursiveCte:{} written}){result.Add(new NativeProcedureWith(written));}
                        else if(operation is NativeProcedureAssignment{Rows.Source.RecursiveCte:{} assigned}){result.Add(new NativeProcedureWith(assigned));}
                        else if(operation is NativeProcedureInsertRows{Rows.Source.RecursiveCte:{} inserted}){result.Add(new NativeProcedureWith(inserted));}
                        result.Add(placed);
                    }
                    return;
            }
            throw Unexpected(statement);
        }

        private void Declare(VariableDeclaratorSyntax variable,bool top,ImmutableArray<NativeScalarStatement>.Builder result){
            var local=(ILocalSymbol)this.Model(variable).GetDeclaredSymbol(variable,cancellationToken)!;
            var value=variable.Initializer?.Value??throw Unexpected(variable);
            if(this.IsStatementClock(variable,local)){this.namedValues.Add(local,value);return;}
            var type=value is InvocationExpressionSyntax call&&this.Symbol(call) is IMethodSymbol method&&IsVariableFunction(method)?this.VariableType(call,method)
                :this.ClockName(value)?.Type??this.DefaultType(local.Type);
            if(type is null||!this.variableTypes.TryAdd(local.Name,type)){throw Unexpected(variable);}
            this.scalarLocals.Add(local,new NativeParameterExpression(local.Name));
            result.Add(new NativeProcedureDeclare(local.Name,type));
            NativeExpression? read=null;
            var first=this.Reading(()=>new NativeScalarSet(local.Name,read=this.VariableValue(value,type)),result);
            var initial=read;
            // SQL の宣言は繰り返しの中でも1度しか効かないので、入れ子の中の宣言では必ず値を入れ直す。
            if(!top||initial is not NativeConstantExpression{Value:null}){result.Add(first);}
        }

        private NativeExpression Predicate(ExpressionSyntax condition,ImmutableArray<NativeScalarStatement>.Builder result){
            NativeExpression? read=null;
            return this.Reading(()=>new NativeScalarSet("",read=this.Condition(condition)),result) is NativeProcedureLocal?new NativeLocalExpression(read!):read!;
        }

        // ---- 手続きの中だけの表 ----
        private readonly Dictionary<ISymbol,NativeTable> workTables=new(SymbolEqualityComparer.Default);
        // いま読んでいる文が読む表。スキーマの名前が空なら、手続きの中だけの表。
        private List<NativeTable> readTables=[];
        private NativeTable Read(NativeTable table){
            this.readTables.Add(table);
            return table;
        }
        private NativeTable? WorkOf(ExpressionSyntax value)=>value is IdentifierNameSyntax&&this.Symbol(value) is ILocalSymbol local?this.workTables.GetValueOrDefault(local):null;
        private NativeTable? WorkRows(ExpressionSyntax value)=>this.WorkSource(value) is{} table?this.Read(table):null;
        // 表の変数なら t.Rows、表の形の引数なら引数そのもの。
        private NativeTable? WorkSource(ExpressionSyntax value)=>value is MemberAccessExpressionSyntax{Name.Identifier.ValueText:"Rows",Expression:var receiver}?this.WorkOf(receiver)
            :value is IdentifierNameSyntax&&this.Symbol(value) is IParameterSymbol parameter?this.workTables.GetValueOrDefault(parameter):null;

        // ---- 表の型 ----
        // 表の型から作った行の型には [SqlName("型の名前")] が付き、列とキーを TableColumns と TableKeys に持つ。スキーマは、行の型を置いたクラスの名前か、そのクラスの [SqlName]。
        private static string? TypeOf(INamedTypeSymbol row)=>row.GetAttributes().FirstOrDefault(static attribute=>attribute.AttributeClass?.ToDisplayString()==DatabaseSqlNames.SqlNameAttribute)
            ?.ConstructorArguments is [{Value:string name}]?name:null;
        private static INamedTypeSymbol? RowOf(IParameterSymbol parameter)=>parameter.Type is INamedTypeSymbol{Name:"IUnorderedEnumerable",TypeArguments:[INamedTypeSymbol{IsRecord:true,IsValueType:true} row]} rows
            &&rows.ContainingNamespace.ToDisplayString()=="Seamless.Collections"?row:null;
        private NativeTableType TableType(INamedTypeSymbol row,ISymbol user,SyntaxNode at){
            // 行の型は、手続きのクラスと同じ名前空間にある、表の型のスキーマのクラスに置いてある。
            if(TypeOf(row) is not{} name||row.ContainingType is not{ContainingType:null} schema||!SymbolEqualityComparer.Default.Equals(schema.ContainingNamespace,user.ContainingNamespace)){throw Unexpected(at);}
            return new(DatabaseSqlNames.Of(schema),name,this.WorkColumns(this.TypeMember(row,TypeColumns,at)),this.WorkKeys(this.TypeMember(row,TypeKeys,at)));
        }
        private ExpressionSyntax TypeMember(INamedTypeSymbol row,string name,SyntaxNode user)=>row.GetMembers(name) is [IFieldSymbol{IsStatic:true,IsReadOnly:true,DeclaringSyntaxReferences:[var declared]}]
            &&declared.GetSyntax(cancellationToken) is VariableDeclaratorSyntax{Initializer.Value:{} value}?value:throw Unexpected(user);
        private NativeTableType? TableParameter(IParameterSymbol parameter,MethodDeclarationSyntax declaration){
            if(RowOf(parameter) is not{} row||TypeOf(row) is null){return null;}
            if(parameter.RefKind!=RefKind.None||parameter.HasExplicitDefaultValue){throw Unexpected(declaration.ParameterList);}
            var type=this.TableType(row,parameter,declaration);
            this.AddWork(parameter,"@"+parameter.Name,row,type.Columns,type.Keys,declaration.ParameterList);
            return type;
        }
        private const string TypeColumns="TableColumns";
        private const string TypeKeys="TableKeys";
        private bool IsTypeMember(ExpressionSyntax value,INamedTypeSymbol row,string name)=>this.Symbol(value) is IFieldSymbol field&&field.Name==name&&SymbolEqualityComparer.Default.Equals(field.ContainingType,row);
        private ImmutableArray<NativeProcedureWorkColumn> WorkColumns(ExpressionSyntax value)=>Elements(value).Select(column=>{
            var described=this.ResultColumn(column);
            var fields=((InvocationExpressionSyntax)column).ArgumentList.Arguments;
            return new NativeProcedureWorkColumn(described.Name,described.SqlType,this.ConstantOf(fields[1].Expression) is true,this.ConstantOf(fields[6].Expression) as string);
        }).ToImmutableArray();
        private ImmutableArray<NativeProcedureWorkKey> WorkKeys(ExpressionSyntax value)=>Elements(value).Select(key=>new NativeProcedureWorkKey(Elements(key).Select(this.TextOf).ToImmutableArray())).ToImmutableArray();
        private void AddWork(ISymbol symbol,string name,INamedTypeSymbol row,ImmutableArray<NativeProcedureWorkColumn> columns,ImmutableArray<NativeProcedureWorkKey> keys,SyntaxNode at){
            // SQL Server は、消した後でも、同じ名前の一時表を1つの手続きで2度作れない。
            if(this.workTables.Values.Any(table=>table.Name.Equals(name,StringComparison.OrdinalIgnoreCase))){throw Unexpected(at);}
            if(name.StartsWith('@')&&!this.variableTypes.TryAdd(name[1..],"table")){throw Unexpected(at);}
            // 行の型は、列を順に受け取って作る。
            var fields=row.InstanceConstructors.FirstOrDefault(static constructor=>constructor.Parameters.Length!=0)?.Parameters??[];
            if(!fields.Select(field=>row.GetMembers(field.Name) is [IPropertySymbol property]?DatabaseSqlNames.Of(property):null).SequenceEqual(columns.Select(static column=>column.Name),StringComparer.Ordinal)){throw Unexpected(at);}
            var primary=keys.FirstOrDefault(key=>key.Columns.All(column=>columns.Any(item=>item.Name==column&&!item.IsNullable)))?.Columns??[];
            this.workTables.Add(symbol,new("",name,name,
                columns.Select((column,index)=>new NativeColumn(column.Name,TypeName(fields[index].Type),column.IsNullable){SourceSqlTypeName=column.SqlType,SourceCollation=column.Collation,MemberName=fields[index].Name}).ToImmutableArray(),primary));
        }
        /// <summary>
        /// 文を1つ読む。手続きの中だけの表を使う文は包んで返す。必要な表を調べる側は中を見ないので、
        /// その文が読む本物の表は、何も書かない IF の条件にして result へ足す。
        /// </summary>
        private NativeScalarStatement Reading(Func<NativeScalarStatement> read,ImmutableArray<NativeScalarStatement>.Builder result){
            var outer=this.readTables;
            this.readTables=[];
            try{
                var statement=read();
                var local=this.readTables.Any(static table=>table.Schema.Length==0);
                if(!local&&statement is not(NativeProcedureCursorOpen or NativeProcedureMerge)){return statement;}
                var real=this.readTables.Where(static table=>table.Schema.Length!=0).Distinct().Select(static table=>(NativeExpression)new NativeScalarQuery(new(table,[]))).ToImmutableArray();
                if(!real.IsEmpty){result.Add(new NativeScalarIf(new NativeSqlOperator(NativeProcedureLocal.Reads,real),[],[]));}
                return local?new NativeProcedureLocal(statement):statement;
            }finally{this.readTables=outer;}
        }
        // var t=new TableVariable<行>(sql,"@t",[列…],[[キー]…],[row=>検査に反する条件…],(番号の列,最初の番号,増やす数)); 一時表は TemporaryTable。
        private NativeScalarStatement? WorkTable(VariableDeclaratorSyntax variable){
            if(variable.Initializer?.Value is not ObjectCreationExpressionSyntax{ArgumentList.Arguments:{Count:5 or 6} arguments} creation
                ||this.Model(creation).GetTypeInfo(creation,cancellationToken).Type is not INamedTypeSymbol{Name:"TableVariable" or "TemporaryTable",TypeArguments:[INamedTypeSymbol{IsRecord:true,IsValueType:true} row]} type
                ||type.ContainingNamespace.ToDisplayString()+"."!=FunctionSpace){return null;}
            var name=this.TextOf(arguments[1].Expression);
            if(name.StartsWith('#')!=(type.Name=="TemporaryTable")){throw Unexpected(variable);}
            var symbol=this.Model(variable).GetDeclaredSymbol(variable,cancellationToken)!;
            var tableType=TypeOf(row) is null?null:this.TableType(row,symbol,variable);
            // 列とキーは、表の型の物をそのまま使う。検査は表の型に無い。
            if(tableType is not null&&(!this.IsTypeMember(arguments[2].Expression,row,TypeColumns)||!this.IsTypeMember(arguments[3].Expression,row,TypeKeys)
                ||name.StartsWith('#')||Elements(arguments[4].Expression).Any())){throw Unexpected(variable);}
            var (columns,keys)=tableType is null?(this.WorkColumns(arguments[2].Expression),this.WorkKeys(arguments[3].Expression)):(tableType.Columns,tableType.Keys);
            this.AddWork(symbol,name,row,columns,keys,variable);
            NativeScalarStatement table=new NativeProcedureWorkTable(name,columns,keys,Elements(arguments[4].Expression).Select(this.ConditionLambda).ToImmutableArray());
            if(arguments.Count==6){
                if(arguments[5].Expression is not TupleExpressionSyntax{Arguments:[var column,var start,var step]}){throw Unexpected(arguments[5]);}
                table=new NativeProcedureNumberedWorkTable((NativeProcedureWorkTable)table,this.TextOf(column.Expression),Whole(start),Whole(step));
            }
            return tableType is null?table:new NativeProcedureTypedWorkTable(table,name,tableType);

            decimal Whole(ArgumentSyntax value)=>this.ConstantOf(value.Expression) is IConvertible number and not string?number.ToDecimal(CultureInfo.InvariantCulture):throw Unexpected(value);
        }
        private NativeScalarStatement WorkOperation(NativeTable table,InvocationExpressionSyntax call){
            this.Read(table);
            var arguments=call.ArgumentList.Arguments;
            switch(this.Symbol(call)?.Name,arguments.Count){
                case ("Insert",2):return this.InsertWork(table,arguments[0],arguments[1].Expression);
                case ("UpdateWhere",2):{
                    // row=>row with{列=値,…}
                    if(arguments[1].Expression is not LambdaExpressionSyntax{ExpressionBody:WithExpressionSyntax{Initializer.Expressions:var changes} body} lambda
                        ||Parameters(lambda) is not [var parameter]||!SymbolEqualityComparer.Default.Equals(this.Symbol(body.Expression),this.Model(parameter).GetDeclaredSymbol(parameter,cancellationToken))){throw Unexpected(arguments[1]);}
                    var columns=ImmutableArray.CreateBuilder<string>();
                    var values=this.WithRow(lambda,()=>changes.Select(change=>{
                        if(change is not AssignmentExpressionSyntax{Left:IdentifierNameSyntax{Identifier.ValueText:var column},Right:var value}){throw Unexpected(change);}
                        columns.Add(this.Symbol(((AssignmentExpressionSyntax)change).Left) is IPropertySymbol property?DatabaseSqlNames.Of(property):column);
                        return this.Expression(value);
                    }).ToImmutableArray());
                    return new NativeProcedureUpdate(table.Schema,table.Name,columns.ToImmutable(),values,this.RowPredicate(arguments[0].Expression));
                }
                case ("Truncate",0) when table.Name.StartsWith('#'):return new NativeProcedureTruncate(table.Schema,table.Name);
                case ("Execute",0) when this.WorkMerge(call) is{} merge:return this.Merge(table,merge.Calls);
                case ("DeleteWhere",1):return new NativeProcedureDelete(table.Schema,table.Name,this.RowPredicate(arguments[0].Expression));
                default:throw Unexpected(call);
            }
        }

        // いま読んでいる INSERT の行のうち、書く列の位置。行の型の、書かない列は null になっている。
        private int[]? writtenColumns;
        private NativeProcedureInsertRows InsertWork(NativeTable table,ArgumentSyntax names,ExpressionSyntax source){
            var columns=Elements(names.Expression).Select(this.TextOf).ToImmutableArray();
            var outer=this.writtenColumns;
            this.writtenColumns=[..columns.Select(column=>table.Columns.Select(static item=>item.Name).ToList().IndexOf(column))];
            try{
                if(this.writtenColumns.Contains(-1)){throw Unexpected(names);}
                if(source is CollectionExpressionSyntax){
                    var values=Elements(source).Select(row=>new NativeProcedureValues(this.WorkValues(row).Select(this.Expression).ToImmutableArray())).ToImmutableArray();
                    return values.IsEmpty?throw Unexpected(source):new(table.Schema,table.Name,columns,values,null);
                }
                // 並べ替えや件数の指定がある行は、結果の列の形で書いてから、作業表の行にしている。
                if(source is InvocationExpressionSyntax{ArgumentList.Arguments:[{Expression:MemberAccessExpressionSyntax{Name.Identifier.ValueText:"Rows",Expression:{} described}},{Expression:LambdaExpressionSyntax{ExpressionBody:{} body} lambda}]} call
                    &&this.Symbol(call) is IMethodSymbol{Name:"Select"} method&&method.ContainingType.ToDisplayString()==EnumerableType
                    &&this.IsResultSet(described)){
                    var (sorted,shown)=this.ResultRows(described);
                    var read=Parameters(lambda) is [var parameter]?this.Model(parameter).GetDeclaredSymbol(parameter,cancellationToken):null;
                    var inOrder=this.WorkValues(body).Select((value,index)=>value.DescendantNodesAndSelf().OfType<ExpressionSyntax>().Where(part=>shown.Length==1||part is MemberAccessExpressionSyntax)
                        .Select(RowItem).Where(item=>item.Row is IdentifierNameSyntax&&SymbolEqualityComparer.Default.Equals(this.Symbol(item.Row),read)).ToArray() is [var item]&&item.Index==index).ToArray();
                    return shown.Length==columns.Length&&inOrder.Length==columns.Length&&inOrder.All(static match=>match)?new(table.Schema,table.Name,columns,[],sorted):throw Unexpected(source);
                }
                var rows=this.Rows(source);
                return rows.Items.Length==columns.Length?new(table.Schema,table.Name,columns,[],rows):throw Unexpected(source);
            }finally{this.writtenColumns=outer;}
        }
        // new 行(…) の、書く列の値。書かない列に値があれば、SQL に戻すと失われるので断る。
        private IEnumerable<ExpressionSyntax> WorkValues(ExpressionSyntax row){
            if(row is not BaseObjectCreationExpressionSyntax{Initializer:null,ArgumentList.Arguments:var values}||values.Any(static value=>value.NameColon is not null)
                ||this.writtenColumns!.Any(index=>index>=values.Count)
                ||values.Where((_,index)=>!this.writtenColumns!.Contains(index)).Any(static value=>!value.Expression.IsKind(SyntaxKind.NullLiteralExpression))){throw Unexpected(row);}
            return this.writtenColumns!.Select(index=>values[index].Expression);
        }

        private string TargetName(ExpressionSyntax target)=>this.Symbol(target) switch{
            ILocalSymbol local when this.scalarLocals.GetValueOrDefault(local) is NativeParameterExpression variable=>variable.Name,
            IParameterSymbol{RefKind:RefKind.None} parameter when parameter.Ordinal>=2||this.readsScalar=>parameter.Name,
            _=>throw Unexpected(target)
        };
        // 代入先の型へ文字を切り詰めるだけの呼び出しは、SQL の代入が自動で行う。
        private NativeExpression VariableValue(ExpressionSyntax value,string type){
            if(value is InvocationExpressionSyntax{ArgumentList.Arguments:[var input,..]} call&&this.Symbol(call) is IMethodSymbol method&&IsVariableFunction(method)
                &&(TypeName(method.ReturnType) is "System.String" or "System.Byte[]"||input.Expression.IsKind(SyntaxKind.NullLiteralExpression))&&this.VariableType(call,method)==type){
                return this.Expression(input.Expression);
            }
            var assigned=this.Assigned(this.Expression(value),type);
            return type is "datetime" or "smalldatetime"?CoarseClock(assigned):assigned;
        }
        private NativeScalarStatement Assignment(AssignmentExpressionSyntax assignment){
            if(assignment.Left is MemberAccessExpressionSyntax){
                if(this.IsWindowMember(assignment.Left,"Line")){return new NativeProcedurePosition(this.NumberOf(assignment.Right));}
                if(this.IsWindowMember(assignment.Left,"StopOnError")&&this.ConstantOf(assignment.Right) is bool stop){return new NativeProcedureOption(NativeProcedureSetting.StopOnError,stop);}
                throw Unexpected(assignment);
            }
            var target=this.TargetName(assignment.Left);
            if(this.WindowCall(assignment.Right) is{Name:"Execute"} call){return this.Execute(call.Arguments,target,[]);}
            return new NativeScalarSet(target,this.VariableValue(assignment.Right,this.variableTypes[target]));
        }

        // 1つの SQL の文が、C# では並んだ文になるもの。戻り値と出力引数を受け取る呼び出しと、
        // 直前の文の行数やエラー番号をまとめて読む代入。SQL では、代入1つごとに行数が変わってしまう。
        private int GroupLength(StatementSyntax[] statements,int start){
            var end=start+1;
            if(this.ProcedureCall(statements[start]) is not null){
                while(end<statements.Length&&this.Received(statements[end]) is not null){end++;}
                return end-start;
            }
            if(!IsStep(statements[start])){return 1;}
            var length=1;
            for(;end<statements.Length&&IsStep(statements[end]);end++){
                if(((AssignmentExpressionSyntax)((ExpressionStatementSyntax)statements[end]).Expression).Right.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>()
                    .Any(access=>this.IsWindowMember(access,"LastRowCount")||this.IsWindowMember(access,"LastErrorNumber"))){length=end-start+1;}
            }
            return length;

            bool IsStep(StatementSyntax statement)=>statement is ExpressionStatementSyntax{Expression:AssignmentExpressionSyntax{RawKind:(int)SyntaxKind.SimpleAssignmentExpression,Left:IdentifierNameSyntax target} step}
                &&this.WindowCall(step.Right) is null&&this.Symbol(target) is ILocalSymbol or IParameterSymbol{RefKind:RefKind.None};
        }
        private (AssignmentExpressionSyntax? Status,SeparatedSyntaxList<ArgumentSyntax> Arguments)? ProcedureCall(StatementSyntax statement){
            var status=(statement as ExpressionStatementSyntax)?.Expression as AssignmentExpressionSyntax;
            return statement is ExpressionStatementSyntax{Expression:var expression}&&this.WindowCall(status?.Right??expression) is{Name:"Execute"} call?(status,call.Arguments):null;
        }
        // 変数 = sql.Output<T>(位置); か、小数の桁を足した形か、長さを合わせる関数で包んだもの。
        private (string Target,int Position)? Received(StatementSyntax statement){
            if(statement is not ExpressionStatementSyntax{Expression:AssignmentExpressionSyntax assignment}){return null;}
            var value=assignment.Right;
            if(value is InvocationExpressionSyntax{ArgumentList.Arguments:[var input,..]} shape&&this.Symbol(shape) is IMethodSymbol method&&IsVariableFunction(method)){value=input.Expression;}
            return this.WindowCall(value) is{Name:"Output",Arguments:[var position,..]}?(this.TargetName(assignment.Left),this.NumberOf(position.Expression)):null;
        }
        private void Group(StatementSyntax[] steps,ImmutableArray<NativeScalarStatement>.Builder result){
            if(this.ProcedureCall(steps[0]) is{} call){
                result.Add(this.Execute(call.Arguments,call.Status is null?null:this.TargetName(call.Status.Left),steps[1..]));
                return;
            }
            var assignments=steps.Select(static step=>(AssignmentExpressionSyntax)((ExpressionStatementSyntax)step).Expression).ToArray();
            var targets=assignments.Select(step=>this.TargetName(step.Left)).ToImmutableArray();
            var values=assignments.Select((step,index)=>this.VariableValue(step.Right,this.variableTypes[targets[index]])).ToImmutableArray();
            result.Add(new NativeProcedureAssignment(new(new(null,[]){Singleton=0},values),targets));
        }

        private NativeProcedureCatch Try(TryStatementSyntax guarded){
            if(guarded.Finally is null&&guarded.Block.Statements is [UsingStatementSyntax{Declaration:null,Expression:{} enter} body]&&this.WindowCall(enter)?.Name=="EnterTry"
                &&guarded.Catches is [{Declaration:{} declaration,Filter.FilterExpression:{} filter,Block.Statements:[UsingStatementSyntax{Declaration:null,Expression:{} received} handler]}]
                &&this.Model(declaration).GetDeclaredSymbol(declaration,cancellationToken) is{} error
                &&this.WindowCall(filter) is{Name:"CanCatch",Arguments:[var tested]}&&SymbolEqualityComparer.Default.Equals(error,this.Symbol(tested.Expression))
                &&this.WindowCall(received) is{Name:"EnterCatch",Arguments:[var caught]}&&SymbolEqualityComparer.Default.Equals(error,this.Symbol(caught.Expression))){
                return new(this.Body(body.Statement),this.Body(handler.Statement));
            }
            throw Unexpected(guarded);
        }

        // 窓口の引数が NULL を受けないために付けた ?? は、SQL では要らない。
        private NativeExpression WithoutFallback(ExpressionSyntax value)=>
            this.Expression(value is BinaryExpressionSyntax{RawKind:(int)SyntaxKind.CoalesceExpression,Right:LiteralExpressionSyntax} fallback?fallback.Left:value);
        // THROW・RAISERROR・EXECUTE の引数には、変数か定数しか書けない。
        private NativeExpression Simple(ExpressionSyntax value){
            var expression=this.WithoutFallback(value);
            while(expression is NativeSqlConversion{Style:null} conversion){expression=conversion.Operand;}
            return expression is NativeParameterExpression or NativeConstantExpression or NativeSqlOperator{Operator:"GlobalVariable" or "DecimalLiteral"}?expression:throw Unexpected(value);
        }

        /// <summary>窓口の呼び出し1つを、SQL の文1つにする。</summary>
        private NativeScalarStatement Operation(ExpressionSyntax expression){
            if(expression is AssignmentExpressionSyntax assignment){return this.Assignment(assignment);}
            if(this.WindowCall(expression) is not{} call){throw Unexpected(expression);}
            var arguments=call.Arguments;
            switch(call.Name,arguments.Count){
                case ("SuppressRowCountNotification",0):return new NativeProcedureOption(NativeProcedureSetting.SuppressRowCount,true);
                case ("BeginTransaction",0):return new NativeProcedureTransaction(NativeTransactionAction.Begin);
                case ("CommitTransaction",0):return new NativeProcedureTransaction(NativeTransactionAction.Commit);
                case ("RollbackTransaction",0):return new NativeProcedureTransaction(NativeTransactionAction.Rollback);
                case ("SaveTransaction",1):return new NativeProcedureTransaction(NativeTransactionAction.Save,this.TextOf(arguments[0].Expression));
                case ("RollbackTransaction",1):return new NativeProcedureTransaction(NativeTransactionAction.RollbackToSavepoint,this.TextOf(arguments[0].Expression));
                case ("Print",1):return new NativeProcedurePrint(this.Expression(arguments[0].Expression));
                case ("Throw",0):return new NativeProcedureThrow(null,null,null);
                case ("Throw",3):return new NativeProcedureThrow(this.Simple(arguments[0].Expression),this.Simple(arguments[1].Expression),this.Simple(arguments[2].Expression));
                case ("RaiseError",3):{
                    var text=arguments[0].Expression;
                    ImmutableArray<NativeExpression> values=[];
                    if(text is InvocationExpressionSyntax{ArgumentList.Arguments:{Count:>0} embedded} formatted
                        &&this.Symbol(formatted) is IMethodSymbol{Name:"Format"} formatter&&formatter.ContainingType.ToDisplayString()==FunctionSpace+"SqlMessage"){
                        text=embedded[0].Expression;
                        values=embedded.Skip(1).Select(value=>this.Simple(value.Expression)).ToImmutableArray();
                    }
                    return new NativeProcedureRaise(this.Simple(text),this.Simple(arguments[1].Expression),this.Simple(arguments[2].Expression),values);
                }
                case ("Execute",_):return this.Execute(arguments,null,[]);
                case ("Write",1):return this.Result(arguments[0].Expression);
                case ("Assign",2):return this.RowAssignment(arguments[0].Expression,arguments[1].Expression);
                case ("Insert",4):return this.Insert(this.WrittenTable(arguments),arguments[2],arguments[3].Expression);
                case ("AllowExplicitIdentity",3):{
                    var table=this.WrittenTable(arguments);
                    return new NativeProcedureExplicitNumbers(table.Schema,table.Name,this.ConstantOf(arguments[2].Expression) is bool allow?allow:throw Unexpected(arguments[2]));
                }
                case ("Truncate",2):{
                    var table=this.WrittenTable(arguments);
                    return new NativeProcedureTruncate(table.Schema,table.Name);
                }
                case ("UpdateWhere",>=4):return this.Update(arguments);
                case ("DeleteWhere",3):{
                    var table=this.WrittenTable(arguments);
                    return new NativeProcedureDelete(table.Schema,table.Name,this.RowPredicate(arguments[2].Expression));
                }
            }
            throw Unexpected(expression);
        }

        // ---- 手続きの呼び出し ----
        private NativeProcedureCall Execute(SeparatedSyntaxList<ArgumentSyntax> arguments,string? status,IReadOnlyList<StatementSyntax> received){
            var outputs=new Dictionary<int,string>();
            foreach(var step in received){
                var (target,position)=this.Received(step)!.Value;
                outputs.Add(position,target);
            }
            var passed=arguments.Skip(2).Select((argument,index)=>{
                if(argument.Expression is not TupleExpressionSyntax{Arguments:[var name,var value]}){throw Unexpected(argument);}
                if(this.WorkSource(value.Expression) is{} table){
                    // 表の型から作った表だけを渡せる。
                    if(outputs.ContainsKey(index)||this.Model(value.Expression).GetTypeInfo(value.Expression,cancellationToken).Type is not INamedTypeSymbol{TypeArguments:[INamedTypeSymbol row]}||TypeOf(row) is null){throw Unexpected(argument);}
                    return new NativeProcedureArgument(this.ConstantOf(name.Expression) as string,new NativeParameterExpression(table.Name[1..]),false);
                }
                var given=this.Simple(value.Expression);
                var output=outputs.Remove(index,out var target);
                if(output&&(given is not NativeParameterExpression variable||variable.Name!=target)){throw Unexpected(argument);}
                return new NativeProcedureArgument(this.ConstantOf(name.Expression) as string,given,output);
            }).ToImmutableArray();
            if(outputs.Count!=0){throw Unexpected(received[0]);}
            return new(this.TextOf(arguments[0].Expression),this.TextOf(arguments[1].Expression),passed,status);
        }

        // ---- 表の書き込み ----
        private NativeTable WrittenTable(SeparatedSyntaxList<ArgumentSyntax> arguments){
            var (schema,name)=(this.TextOf(arguments[0].Expression),this.TextOf(arguments[1].Expression));
            return this.tables.Values.SingleOrDefault(item=>item.Schema==schema&&item.Name==name)??throw new Unsupported("NATIVE_SQL_PROCEDURE",$"書き込み先の表 {schema}.{name} がありません。",arguments[1]);
        }
        private static IEnumerable<ExpressionSyntax> Elements(ExpressionSyntax value)=>value is CollectionExpressionSyntax collection
            ?collection.Elements.Select(static element=>element is ExpressionElementSyntax item?item.Expression:throw Unexpected(element)):throw Unexpected(value);
        private NativeExpression? RowPredicate(ExpressionSyntax lambda){
            if(lambda is LambdaExpressionSyntax{ExpressionBody:{} body}&&this.ConstantOf(body) is true){return null;}
            return this.ConditionLambda(lambda);
        }
        private NativeProcedureInsertRows Insert(NativeTable table,ArgumentSyntax names,ExpressionSyntax source){
            var columns=Elements(names.Expression).Select(this.TextOf).ToImmutableArray();
            if(columns.IsEmpty){
                // 列を1つも書かない行。SQL では DEFAULT VALUES になり、1行だけを入れる。
                return source is CollectionExpressionSyntax&&Elements(source).ToArray() is [DefaultExpressionSyntax row]&&this.Model(row).GetTypeInfo(row,cancellationToken).Type?.ToDisplayString()=="System.ValueTuple"
                    ?new(table.Schema,table.Name,[],[new([])],null):throw Unexpected(source);
            }
            if(columns.Any(column=>!table.Columns.Any(item=>item.Name==column))){throw Unexpected(names);}
            // 並べ替えや件数の指定がある行は、結果の列の形で書かれている。
            if(source is MemberAccessExpressionSyntax{Name.Identifier.ValueText:"Rows",Expression:{} described}&&this.IsResultSet(described)){
                var (sorted,shown)=this.ResultRows(described);
                return shown.Length==columns.Length?new(table.Schema,table.Name,columns,[],sorted):throw Unexpected(source);
            }
            if(source is not CollectionExpressionSyntax){
                var rows=this.Rows(source);
                return rows.Items.Length==columns.Length?new(table.Schema,table.Name,columns,[],rows):throw Unexpected(source);
            }
            var values=Elements(source).Select(row=>new NativeProcedureValues(RowValues(row).Select(this.Expression).ToImmutableArray())).ToImmutableArray();
            return values.IsEmpty||values.Any(row=>row.Values.Length!=columns.Length)?throw Unexpected(source):new(table.Schema,table.Name,columns,values,null);
        }
        private NativeProcedureUpdate Update(SeparatedSyntaxList<ArgumentSyntax> arguments){
            var table=this.WrittenTable(arguments);
            var columns=ImmutableArray.CreateBuilder<string>();
            var values=ImmutableArray.CreateBuilder<NativeExpression>();
            ImmutableArray<NativeScalarSet> reads=[];
            NativeProcedureInsertRows? output=null;
            var next=3;
            if(arguments[next].Expression is LambdaExpressionSyntax{Block:{} block} read){
                reads=this.WithRow(read,()=>block.Statements.Select(statement=>{
                    if(statement is not ExpressionStatementSyntax{Expression:AssignmentExpressionSyntax{RawKind:(int)SyntaxKind.SimpleAssignmentExpression} assignment}){throw Unexpected(statement);}
                    var target=this.TargetName(assignment.Left);
                    return new NativeScalarSet(target,this.VariableValue(assignment.Right,this.variableTypes[target]));
                }).ToImmutableArray());
                next++;
            }else if(this.ConstantOf(arguments[next].Expression) is null&&arguments[next].Expression.IsKind(SyntaxKind.NullLiteralExpression)){next++;}
            if(arguments[next].Expression is TupleExpressionSyntax{Arguments:{Count:4} written}){
                var target=this.WrittenTable(written);
                var targets=Elements(written[2].Expression).Select(this.TextOf).ToImmutableArray();
                if(written[3].Expression is not LambdaExpressionSyntax{ExpressionBody:{} row} lambda||targets.Any(column=>!target.Columns.Any(item=>item.Name==column))){throw Unexpected(arguments[next]);}
                var items=this.WithRow(lambda,()=>RowValues(row).Select(this.Expression).ToImmutableArray());
                if(items.Length!=targets.Length){throw Unexpected(row);}
                output=new(target.Schema,target.Name,targets,[new(items)],null);
                next++;
            }
            foreach(var argument in arguments.Skip(next)){
                if(argument.Expression is not TupleExpressionSyntax{Arguments:[var member,var value]}){throw Unexpected(argument);}
                var name=this.TextOf(member.Expression);
                columns.Add((table.Columns.SingleOrDefault(column=>column.MemberName==name)??throw Unexpected(member)).Name);
                values.Add(this.Lambda(value.Expression));
            }
            return new(table.Schema,table.Name,columns.ToImmutable(),values.ToImmutable(),this.RowPredicate(arguments[2].Expression)){Reads=reads,Output=output};
        }

        // ---- 照合して書く文 ----
        // 相手の行を受ける引数。その列は、書く表の行の列と分けて持つ。
        private ISymbol? mergeItem;
        // sql.Merge<行>("dbo","Work").Using(相手の行,…,条件).WhenMatched(…).Update(…)….Execute() の、呼び出しの並び。
        private List<(string Name,SeparatedSyntaxList<ArgumentSyntax> Arguments)>? MergeCalls(InvocationExpressionSyntax call){
            var calls=new List<(string,SeparatedSyntaxList<ArgumentSyntax>)>();
            for(ExpressionSyntax? step=call;step is InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax access} current;step=access.Expression){
                calls.Insert(0,(access.Name.Identifier.ValueText,current.ArgumentList.Arguments));
                if(this.WindowCall(current) is{} first){return first.Name=="Merge"&&calls is [_,("Using",_),..,("Execute",_)]?calls:null;}
            }
            return null;
        }
        // 手続きの中だけの表への照合。 t.Merge().Using(…)….Execute()
        private (NativeTable Table,List<(string Name,SeparatedSyntaxList<ArgumentSyntax> Arguments)> Calls)? WorkMerge(ExpressionSyntax value){
            var calls=new List<(string,SeparatedSyntaxList<ArgumentSyntax>)>();
            while(value is InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax access} call){
                calls.Insert(0,(access.Name.Identifier.ValueText,call.ArgumentList.Arguments));
                value=access.Expression;
            }
            return calls is [("Merge",{Count:0}),("Using",_),..,("Execute",{Count:0})]&&this.WorkOf(value) is{} table?(table,calls):null;
        }
        private NativeProcedureMerge Merge(NativeTable table,List<(string Name,SeparatedSyntaxList<ArgumentSyntax> Arguments)> calls){
            var used=calls[1].Arguments;
            // 行を探すキーは、条件の一部を写した物なので、条件だけを読む。
            if(used.Count is not(2 or 4)){throw Unexpected(used[0]);}
            var source=this.Query(used[0].Expression);
            var on=this.MergeLambda(used[^1].Expression,true,true,this.Condition);
            var rules=ImmutableArray.CreateBuilder<NativeMergeRule>();
            for(var index=2;index<calls.Count-1;index+=2){
                var (when,tests)=calls[index];
                var (action,values)=calls[index+1];
                var (row,item)=when switch{"WhenMatched"=>(true,true),"WhenNotMatched"=>(false,true),"WhenNotMatchedBySource"=>(true,false),_=>throw Unexpected(used[0])};
                var test=tests is [var condition]?this.MergeLambda(condition.Expression,row,item,this.Condition):null;
                rules.Add(new(row,item,test,action,action switch{
                    "Delete"=>[],
                    "Insert"=>Elements(values[0].Expression).Select(this.TextOf).ToImmutableArray(),
                    "Update"=>values.Select(value=>value.Expression is TupleExpressionSyntax{Arguments:[var member,_]}&&this.TextOf(member.Expression) is var name
                        ?(table.Columns.SingleOrDefault(column=>column.MemberName==name)??throw Unexpected(member)).Name:throw Unexpected(value)).ToImmutableArray(),
                    _=>throw Unexpected(used[0])
                },action switch{
                    "Insert"=>this.MergeLambda(values[1].Expression,row,item,body=>RowValues(body).Select(this.Expression).ToImmutableArray()),
                    "Update"=>values.Select(value=>this.MergeLambda(((TupleExpressionSyntax)value.Expression).Arguments[1].Expression,row,item,this.Expression)).ToImmutableArray(),
                    _=>[]
                }));
                var rule=rules[^1];
                if(rule.Columns.Length!=rule.Values.Length||rule.Columns.Any(column=>!table.Columns.Any(known=>known.Name==column))){throw Unexpected(used[0]);}
            }
            return new(table.Schema,table.Name,source,on,rules.ToImmutable());
        }
        // 書く表の行と、相手の行の、両方か片方を受ける式を読む。
        private T MergeLambda<T>(ExpressionSyntax value,bool row,bool item,Func<ExpressionSyntax,T> read){
            if(value is not LambdaExpressionSyntax{ExpressionBody:{} body} lambda||Parameters(lambda) is var parameters&&parameters.Length!=(row&&item?2:1)){throw Unexpected(value);}
            ISymbol? Symbol(int index)=>this.Model(parameters[index]).GetDeclaredSymbol(parameters[index],cancellationToken);
            var (outerRow,outerItem)=(this.activeRow,this.mergeItem);
            this.activeRow=row?Symbol(0):null;
            this.mergeItem=item?Symbol(parameters.Length-1):null;
            // 相手の行も、副問い合わせの外側の行として読める。
            this.subqueryRows.Add(this.mergeItem);
            try{return read(body);}finally{
                this.subqueryRows.RemoveAt(this.subqueryRows.Count-1);
                (this.activeRow,this.mergeItem)=(outerRow,outerItem);
            }
        }

        // ---- 問い合わせ ----
        private NativeProcedureResult Result(ExpressionSyntax value){
            var (rows,columns)=this.ResultRows(value);
            return new(rows,columns);
        }
        private (NativeProcedureRows Rows,ImmutableArray<NativeProcedureColumn> Columns) ResultRows(ExpressionSyntax value){
            int? top=null;
            int? visible=null;
            var order=ImmutableArray.CreateBuilder<NativeProcedureOrder>();
            if(value is InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax limited,ArgumentList.Arguments:[var limit]} take&&IsResultCall(take,"WithSqlTop")){
                top=this.NumberOf(limit.Expression);
                value=limited.Expression;
            }
            if(value is InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax sorted,ArgumentList.Arguments:var keys} sort&&IsResultCall(sort,"WithSqlOrder")){
                foreach(var key in keys){
                    if(key.Expression is TupleExpressionSyntax{Arguments:[var column,var direction]}&&this.ConstantOf(direction.Expression) is bool descending){order.Add(new(this.NumberOf(column.Expression),descending));}
                    else if(visible is null&&order.Count==0){visible=ShownColumns(key.Expression);}
                    else{throw Unexpected(key);}
                }
                value=sorted.Expression;
            }
            if(this.ResultParts(value) is not var (described,source)){throw Unexpected(value);}
            var rows=this.Rows(source) with{Order=order.ToImmutable(),Top=top};
            var columns=Elements(described).Select(this.ResultColumn).ToImmutableArray();
            if(columns.Length!=rows.Items.Length||visible>columns.Length||rows.Order.Any(key=>key.Column<0||key.Column>=columns.Length)){throw Unexpected(value);}
            // 型の変換が要るのは、式の自然な型が、C# に書いた結果の列の型と違うときだけ。
            var items=rows.Items.Select((item,index)=>this.NaturalType(item)==columns[index].SqlType||item is NativeColumnExpression or NativeConstantExpression{Value:null}
                ?item:this.Widened(item,columns[index].SqlType) is var wide&&!ReferenceEquals(wide,item)?wide:new NativeSqlConversion(columns[index].SqlType,item)).ToImmutableArray();
            for(var index=0;index<items.Length;index++){this.naturalTypes[items[index]]=columns[index].SqlType;}
            return(rows with{Items=items},visible is{} count?columns[..count]:columns);

            bool IsResultCall(InvocationExpressionSyntax call,string name)=>this.Symbol(call) is IMethodSymbol method&&method.Name==name&&IsResultSet(method.ContainingType);
        }
        private NativeProcedureColumn ResultColumn(ExpressionSyntax value){
            if(value is not InvocationExpressionSyntax{ArgumentList.Arguments:[var name,_,var type,var length,var precision,var scale,..]} call
                ||this.Symbol(call) is not IMethodSymbol{Name:"FromSql"} method||method.ContainingType.ToDisplayString()!="Seamless.Database.ResultColumn"){throw Unexpected(value);}
            var sqlType=this.TextOf(type.Expression);
            return new(this.TextOf(name.Expression),sqlType switch{
                "nvarchar" or "varchar" or "nchar" or "char" or "varbinary" or "binary"=>Sized(sqlType,(this.ConstantOf(length.Expression) as int?)??-1),
                "decimal" or "numeric"=>FormattableString.Invariant($"decimal({this.NumberOf(precision.Expression)},{this.NumberOf(scale.Expression)})"),
                "datetime2" or "time" or "datetimeoffset" when this.ConstantOf(scale.Expression) is not null=>FormattableString.Invariant($"{sqlType}({this.NumberOf(scale.Expression)})"),
                _=>sqlType
            });
        }
        private string? NaturalType(NativeExpression expression)=>expression switch{
            NativeSqlConversion conversion=>conversion.Type,
            NativeParameterExpression variable=>this.variableTypes.GetValueOrDefault(variable.Name),
            NativeConstantExpression{Value:int}=>"int",
            _=>this.naturalTypes.GetValueOrDefault(expression)
        };
        // 式を SQL に書いたときの、値の型。
        private readonly Dictionary<NativeExpression,string> naturalTypes=new(ReferenceEqualityComparer.Instance);
        private NativeExpression Typed(ExpressionSyntax value){
            var expression=this.Expression(value);
            if(this.TypeOf(value) is{} type){this.naturalTypes[expression]=TypeText(type);}
            return expression;
        }
        // 変数へ入れるとき、SQL が自分で行う変換は書かない。
        private NativeExpression Assigned(NativeExpression value,string type){
            if(value is not NativeSqlConversion{Style:null} conversion||conversion.Type!=type||ReadType(type) is not{} target||ReadType(this.NaturalType(conversion.Operand)) is not{} source){return value;}
            return SqlTypeRules.IsNumeric(source)&&SqlTypeRules.IsNumeric(target)||SqlTypeRules.IsTemporal(source)&&SqlTypeRules.IsTemporal(target)?conversion.Operand:value;
        }

        // 射影した行。元の問い合わせと、行ごとの値に分ける。
        private NativeProcedureRows Rows(ExpressionSyntax value){
            while(value is ParenthesizedExpressionSyntax parenthesized){value=parenthesized.Expression;}
            if(value is not InvocationExpressionSyntax{ArgumentList.Arguments:var arguments} call||this.Symbol(call) is not IMethodSymbol method){throw Unexpected(value);}
            var owner=(method.ReducedFrom??method).ContainingType.ToDisplayString();
            var operands=arguments.Select(static argument=>argument.Expression).ToList();
            if(method.ReducedFrom is not null){operands.Insert(0,((MemberAccessExpressionSyntax)call.Expression).Expression);}
            // Concat の左右に付く、読んだ順に並んだ列として扱う印。SQL では要らない。
            if(owner==EnumerableType&&method.Name=="AsEnumerable"&&operands is [var ordered]){return this.Rows(ordered);}
            if(this.RecursiveRows(call,method,this.Rows) is{} recursive){return recursive.Rows with{Source=recursive.Rows.Source with{RecursiveCte=recursive.Definition}};}
            if(owner==EnumerableType&&method.Name=="Concat"&&operands is [var first,var second]){
                var (left,right)=(Projected(this.Rows(first)),Projected(this.Rows(second)));
                return Named(left with{Stages=left.Stages.Add(new NativeSetOperation(right,"Concat"))});
            }
            if(operands is not [var source,LambdaExpressionSyntax lambda]||method.Name!="Select"||owner is not(EnumerableType or "Seamless.Linq.Set" or "Seamless.Linq.Enumerable")){throw Unexpected(value);}
            // 1つの値だけの行を、そのまま渡す射影。
            if(this.flow is not null&&owner==EnumerableType&&lambda is SimpleLambdaExpressionSyntax{Parameter.Identifier.ValueText:var whole,ExpressionBody:IdentifierNameSyntax same}&&same.Identifier.ValueText==whole){return this.Rows(source);}
            var input=this.Query(source);
            var singleton=input.Singleton.HasValue&&Parameters(lambda) is [var parameter]?this.Model(parameter).GetDeclaredSymbol(parameter,cancellationToken):null;
            var group=Grouping(input);
            if(singleton is not null){this.singletonRows.Add(singleton);}
            try{
                var items=this.ReadProjection(lambda,group,body=>
                    (this.writtenColumns is not null&&body is ObjectCreationExpressionSyntax?this.WorkValues(body)
                        :this.flow is not null&&body is ObjectCreationExpressionSyntax{ArgumentList:{} given}?[..given.Arguments.Select(static argument=>argument.Expression)]:RowValues(body)).Select(this.Typed).ToImmutableArray());
                var rows=new NativeProcedureRows(input,items);
                // 集合の射影は、同じ行を1つにまとめる。
                var distinct=owner=="Seamless.Linq.Set";
                if(group is null&&!distinct&&!input.Stages.Any(static stage=>stage is NativeOrder)){return rows;}
                var full=Projected(rows);
                return Named(distinct?full with{Stages=full.Stages.Add(new NativeDistinct())}:full);
            }finally{if(singleton is not null){this.singletonRows.Remove(singleton);}}

            static string Column(int index)=>"C"+(index+1).ToString(CultureInfo.InvariantCulture);
            static NativeQuery Projected(NativeProcedureRows rows)=>
                NativeExpressionMap.SelectGroups(rows.Source,rows.Items.Select(static(item,index)=>new NativeProjection(Column(index),item)).ToImmutableArray());
            static NativeProcedureRows Named(NativeQuery query)=>new(query,query.Stages.OfType<NativeSelect>().Last().Columns
                .Select(static column=>(NativeExpression)new NativeColumnExpression(column.Name)).ToImmutableArray());
        }

        /// <summary>自分自身を使う WITH(再帰)を読む。その形でなければ null。結果の行は、全部の段の行を見る式として read で読む。</summary>
        private (T Rows,NativeRecursiveCte Definition)? RecursiveRows<T>(InvocationExpressionSyntax call,IMethodSymbol method,Func<ExpressionSyntax,T> read){
            if(method.ReducedFrom is not null||method.Name!="Project"||method.ContainingType.ToDisplayString()!=FunctionSpace+"SqlRecursiveCte"
                ||call.ArgumentList.Arguments is not [var anchor,{Expression:LambdaExpressionSyntax{ExpressionBody:{} stepBody} step},{Expression:LambdaExpressionSyntax{ExpressionBody:{} rows} result},var limit]
                ||Parameters(step) is not [var frontier]||Parameters(result) is not [var accumulated]
                ||this.Model(frontier).GetDeclaredSymbol(frontier,cancellationToken) is not IParameterSymbol frontierSymbol
                ||this.Model(accumulated).GetDeclaredSymbol(accumulated,cancellationToken) is not IParameterSymbol accumulatedSymbol
                ||this.Model(limit.Expression).GetConstantValue(limit.Expression,cancellationToken).Value is not(int maximum and >=0 and <=32767)){return null;}
            if(this.recursiveSource is not null){throw new Unsupported("NATIVE_SQL_PROCEDURE","再帰 CTE の入れ子は復元できません。",call);}
            try{
                var initial=this.Query(anchor.Expression);
                if(initial.Stages.LastOrDefault() is not NativeSelect selection||selection.Columns.IsEmpty){
                    throw new Unsupported("NATIVE_SQL_PROCEDURE","再帰 CTE の初期列を読み取れません。",anchor);
                }
                var names=selection.Columns.Select(static column=>column.Name).ToImmutableArray();
                this.recursiveSource=(frontierSymbol,names);
                var next=this.Query(stepBody);
                if(next.Stages.LastOrDefault() is not NativeSelect nextSelection||!nextSelection.Columns.Select(static column=>column.Name).SequenceEqual(names,StringComparer.Ordinal)){
                    throw new Unsupported("NATIVE_SQL_PROCEDURE","再帰 CTE の初期項と再帰項の列が一致しません。",step);
                }
                this.recursiveSource=(accumulatedSymbol,names);
                return (read(rows),new(initial,next,names,maximum));
            }finally{this.recursiveSource=null;}
        }

        // 行を全部読み終えてから1行ずつ動かす繰り返し。SQL では、始めた時の行を読むカーソルにする。
        private void Cursor(ForEachStatementSyntax loop,ImmutableArray<NativeScalarStatement>.Builder result){
            if(loop.Expression is not InvocationExpressionSyntax{ArgumentList.Arguments:[{Expression:var source}]} call||this.Symbol(call) is not IMethodSymbol{Name:"ToArray"} method
                ||method.ContainingType.ToDisplayString()!=EnumerableType||this.Model(loop).GetDeclaredSymbol(loop,cancellationToken) is not{} row){throw Unexpected(loop.Expression);}
            // 並べ替えや件数の指定がある行は、結果の列の形で書かれている。
            var described=source is MemberAccessExpressionSyntax{Name.Identifier.ValueText:"Rows",Expression:{} value}&&this.IsResultSet(value)?value:null;
            NativeProcedureRows rows;
            string[] types;
            var (outer,read)=(this.readTables,new List<NativeTable>());
            this.readTables=read;
            if(described is not null){
                (rows,var columns)=this.ResultRows(described);
                types=[..columns.Select(static column=>column.SqlType)];
            }else{
                rows=this.Rows(source);
                types=[..rows.Items.Select((item,index)=>this.NaturalType(item)??throw new Unsupported("NATIVE_SQL_PROCEDURE",$"繰り返しで読む {index+1} 番目の値の、SQL の型が決まりません。",source))];
            }
            this.readTables=outer;
            var name=loop.Identifier.ValueText;
            var items=types.Select((type,index)=>{
                var local=FormattableString.Invariant($"{name}Item{index+1}");
                while(!this.variableTypes.TryAdd(local,type)){local+="_";}
                return new NativeParameterExpression(local);
            }).ToArray();
            this.assignedRows.Add(row,[..items]);
            ImmutableArray<NativeScalarStatement> body;
            try{body=this.Body(loop.Statement);}
            finally{this.assignedRows.Remove(row);}
            // 先頭で同じ型の変数へ入れるだけの値は、その変数へ直に読む。
            var reads=loop.Statement.DescendantNodes().OfType<ExpressionSyntax>().Select(node=>(Item:RowItem(node),Node:node))
                .Where(read=>read.Item.Row is IdentifierNameSyntax receiver&&SymbolEqualityComparer.Default.Equals(this.Symbol(receiver),row)
                    &&(read.Node is not IdentifierNameSyntax||read.Node.Parent is not MemberAccessExpressionSyntax))
                .GroupBy(static read=>read.Item.Index).ToDictionary(static group=>group.Key,static group=>group.Count());
            var targets=items.Select(static item=>item.Name).ToArray();
            var direct=0;
            for(;direct<body.Length&&body[direct] is NativeScalarSet{Value:NativeParameterExpression variable} set&&Array.IndexOf(items,variable) is>=0 and var index
                &&this.variableTypes[set.Name]==types[index]&&reads.GetValueOrDefault(index)==1&&!targets.Contains(set.Name);direct++){targets[index]=set.Name;}
            foreach(var (item,index) in items.Select(static (item,index)=>(item,index))){
                if(targets[index]==item.Name){result.Insert(result is [..,NativeProcedurePosition]?result.Count-1:result.Count,new NativeProcedureDeclare(item.Name,types[index]));}
            }
            // TRY の中で失敗すると、閉じる文まで進まない。同じ名前でまた開けるように、残っていれば先に消す。
            var renewed=loop.Ancestors().OfType<TryStatementSyntax>().Any(static guarded=>
                guarded.Ancestors().Any(static node=>node is WhileStatementSyntax or ForEachStatementSyntax));
            // 読む表の目印より先に置く。カーソルを書けない製品は、カーソルを理由にして断る。
            var opened=result.Count;
            result.Insert(opened,this.Reading(()=>{
                this.readTables.AddRange(read);
                return new NativeProcedureCursorOpen(name,rows,items.Length,renewed);
            },result));
            var one=new NativeConstantExpression(1);
            result.Add(new NativeProcedureWhile(new NativeBinaryExpression("==",one,one),[new NativeProcedureCursorFetch(name,[..targets]),..body.Skip(direct)]));
            result.Add(new NativeProcedureCursorClose(name));
        }
        // 1行の中の値を読む式。row・row.Item2 の形。
        private static (int Index,ExpressionSyntax? Row) RowItem(ExpressionSyntax expression)=>expression switch{
            IdentifierNameSyntax=>(0,expression),
            MemberAccessExpressionSyntax access when access.Name.Identifier.ValueText.StartsWith("Item",StringComparison.Ordinal)
                &&int.TryParse(access.Name.Identifier.ValueText.AsSpan(4),NumberStyles.None,CultureInfo.InvariantCulture,out var number)=>(number-1,access.Expression),
            _=>(-1,null)
        };

        private NativeProcedureAssignment RowAssignment(ExpressionSyntax source,ExpressionSyntax assign){
            if(assign is not LambdaExpressionSyntax{Block:{} block} lambda||Parameters(lambda) is not [var parameter]
                ||this.Model(parameter).GetDeclaredSymbol(parameter,cancellationToken) is not{} row){throw Unexpected(assign);}
            // 並べ替えや件数の指定がある行は、結果の列の形で書かれている。
            var rows=this.IsResultSet(source)?this.ResultRows(source).Rows:this.Rows(source);
            var targets=ImmutableArray.CreateBuilder<string>();
            var values=ImmutableArray.CreateBuilder<NativeExpression>();
            this.assignedRows.Add(row,rows.Items);
            try{
                foreach(var statement in block.Statements){
                    if(statement is not ExpressionStatementSyntax{Expression:AssignmentExpressionSyntax{RawKind:(int)SyntaxKind.SimpleAssignmentExpression} assignment}){throw Unexpected(statement);}
                    var target=this.TargetName(assignment.Left);
                    targets.Add(target);
                    values.Add(this.VariableValue(assignment.Right,this.variableTypes[target]));
                }
            }finally{this.assignedRows.Remove(row);}
            // 並べ替えだけに使う値は、代入する値の後ろに残す。
            var hidden=rows.Order.Select(static key=>key.Column).Distinct().ToArray();
            var order=rows.Order.Select(key=>key with{Column=targets.Count+Array.IndexOf(hidden,key.Column)}).ToImmutableArray();
            return new(rows with{Items=[..values,..hidden.Select(index=>rows.Items[index])],Order=order},targets.ToImmutable());
        }

        // ---- 式 ----
        /// <summary>文を実行する手続きだけに出てくる式。ほかの式は null を返し、共通の読み解きに任せる。</summary>
        private NativeExpression? StatementExpression(ExpressionSyntax expression){
            if(expression is ParenthesizedExpressionSyntax){return null;}
            var constant=this.Model(expression).GetConstantValue(expression,cancellationToken);
            if(constant.HasValue){
                return constant.Value switch{
                    decimal number when !number.ToString(CultureInfo.InvariantCulture).Contains('.')=>new NativeSqlOperator("DecimalLiteral",[new NativeConstantExpression(number)]),
                    int.MinValue=>new NativeSqlConversion("int",new NativeConstantExpression(int.MinValue)),
                    _=>null
                };
            }
            if(this.assignedRows.Count!=0&&RowItem(expression) is{Index:>=0,Row:IdentifierNameSyntax name} read&&this.Symbol(name) is{} symbol
                &&this.assignedRows.TryGetValue(symbol,out var assigned)&&read.Index<assigned.Length){return assigned[read.Index];}
            if(this.mergeItem is not null&&this.TryColumnPath(expression,out var path,out var root)&&SymbolEqualityComparer.Default.Equals(root,this.mergeItem)){
                return new NativeSqlOperator(NativeProcedureMerge.Item,[new NativeConstantExpression(path)]);
            }
            switch(expression){
                case CastExpressionSyntax cast:return this.StatementCast(cast);
                case MemberAccessExpressionSyntax member when SymbolEqualityComparer.Default.Equals(this.Symbol(member.Expression),this.procedureWindow):
                    return member.Name.Identifier.ValueText switch{
                        "TransactionCount"=>Global("TRANCOUNT"),
                        "LastRowCount"=>Global("ROWCOUNT"),
                        "LastErrorNumber"=>Global("ERROR"),
                        "LastIdentity"=>Global("IDENTITY"),
                        "TransactionState"=>new NativeSqlOperator("TransactionState",[]),
                        "CurrentUser"=>new NativeSqlOperator("CurrentUser",[]),
                        "ScopeIdentity"=>Call("SCOPE_IDENTITY"),
                        _=>throw Unexpected(member)
                    };
                case ConditionalAccessExpressionSyntax{Expression:var error,WhenNotNull:MemberBindingExpressionSyntax field} when this.IsWindowMember(error,"Error"):
                    return field.Name.Identifier.ValueText is "Number" or "Severity" or "State" or "Procedure" or "Line" or "Message"
                        ?new NativeSqlOperator("Error"+field.Name.Identifier.ValueText,[]):throw Unexpected(field);
                case InvocationExpressionSyntax number when this.WindowCall(number) is{Name:"NextValue",Arguments:[var schema,var sequence]}:
                    return new NativeSqlOperator("NextValue",[new NativeConstantExpression(this.TextOf(schema.Expression)),new NativeConstantExpression(this.TextOf(sequence.Expression))]);
                case InvocationExpressionSyntax call when this.Symbol(call) is IMethodSymbol method:return this.StatementCall(call,method);
                default:return null;
            }
            static NativeSqlOperator Global(string name)=>new("GlobalVariable",[new NativeConstantExpression(name)]);
        }
        private static NativeSqlOperator Call(string name,params ImmutableArray<NativeExpression> arguments)=>new("Function",[new NativeConstantExpression(name),..arguments]);
        // 同じ型への変換は重ねない。
        private static NativeExpression To(string type,NativeExpression value,int? style=null)=>
            type=="datetime"&&CoarseClock(value) is var clock&&!ReferenceEquals(clock,value)?clock:type is "date" or "smalldatetime"&&!ReferenceEquals(CoarseClock(value),value)?To(type,CoarseClock(value),style):
            // money への変換は、もともと小数4桁に四捨五入する。
            style is null&&type is "money" or "smallmoney"&&value is NativeSqlOperator{Operator:"Round",Operands:[var exact,NativeConstantExpression{Value:4}]}?To(type,exact):
            style is null&&value is NativeSqlConversion conversion&&conversion.Type==type?value:new NativeSqlConversion(type,value,style);

        private NativeExpression? StatementCast(CastExpressionSyntax cast){
            var inner=Peel(cast.Expression);
            if(inner.IsKind(SyntaxKind.NullLiteralExpression)){return new NativeConstantExpression(null);}
            if(this.Model(cast.Expression).GetTypeInfo(cast.Expression,cancellationToken).Type is not{} source||this.Model(cast.Type).GetTypeInfo(cast.Type,cancellationToken).Type is not{} target){return null;}
            var (from,to)=(UnwrapNullable(source).SpecialType,UnwrapNullable(target).SpecialType);
            if(from==to||Numeric(from) is null||Numeric(to) is not{} type){return null;}
            if(to==SpecialType.System_Decimal){return from is SpecialType.System_Single or SpecialType.System_Double?throw Unexpected(cast):null;}
            return To(type,this.Expression(cast.Expression));

            static string? Numeric(SpecialType value)=>value switch{
                SpecialType.System_Byte=>"tinyint",SpecialType.System_Int16=>"smallint",SpecialType.System_Int32=>"int",SpecialType.System_Int64=>"bigint",
                SpecialType.System_Single=>"real",SpecialType.System_Double=>"float",SpecialType.System_Decimal=>"decimal",_=>null
            };
        }
        private ExpressionSyntax Peel(ExpressionSyntax value){
            while(true){
                if(value is ParenthesizedExpressionSyntax parenthesized){value=parenthesized.Expression;}
                else{return value;}
            }
        }
        // 計算の途中の型へ広げるだけの C# の変換を外す。
        private ExpressionSyntax Unwiden(ExpressionSyntax value,SpecialType wider){
            value=Peel(value);
            return value is CastExpressionSyntax cast&&this.Model(cast.Type).GetTypeInfo(cast.Type,cancellationToken).Type is{} type&&UnwrapNullable(type).SpecialType==wider
                &&this.Model(cast.Expression).GetTypeInfo(cast.Expression,cancellationToken).Type is{} source
                &&UnwrapNullable(source).SpecialType is SpecialType.System_Byte or SpecialType.System_Int16 or SpecialType.System_Int32 or SpecialType.System_Int64?Peel(cast.Expression):value;
        }
        private (string Name,ExpressionSyntax[] Arguments)? Function(ExpressionSyntax value,string owner){
            return Peel(value) is InvocationExpressionSyntax call&&this.Symbol(call) is IMethodSymbol method&&method.ContainingType.ToDisplayString()==FunctionSpace+owner
                ?(method.Name,[..call.ArgumentList.Arguments.Select(static argument=>argument.Expression)]):null;
        }
        private string? CollationOf(ExpressionSyntax value)=>this.Function(value,"SqlCollation") is{Name:"Get",Arguments:[var name]}?this.TextOf(name):null;
        private static NativeExpression Collated(NativeExpression value,string collation)=>new NativeSqlOperator("Collate",[value,new NativeConstantExpression(collation)]);

        private NativeExpression? StatementCall(InvocationExpressionSyntax call,IMethodSymbol method){
            var owner=method.ContainingType.ToDisplayString();
            var arguments=call.ArgumentList.Arguments.Select(static argument=>argument.Expression).ToArray();
            if(owner==EnumerableType&&method.Name is "Count" or "LongCount"&&method.ReducedFrom is null&&arguments is [var counted]&&!this.IsGroup(counted)){
                return this.Aggregated(counted,new NativeGroupedAggregate(method.Name=="LongCount"?"COUNT_BIG":"COUNT",null,false));
            }
            if(owner=="System.Convert"&&method.Name=="FromHexString"&&arguments is [var digits16]&&this.ConstantOf(digits16) is string bytes){
                return new NativeSqlOperator("BinaryLiteral",[new NativeConstantExpression(bytes)]);
            }
            if(owner==postgreSqlFunctions){return this.PostgreSqlCall(method,arguments);}
            if(!owner.StartsWith(FunctionSpace,StringComparison.Ordinal)){return null;}
            switch(owner[FunctionSpace.Length..]){
                case "SqlVariable":return To(this.VariableType(call,method),this.Expression(arguments[0]));
                case "SystemFunctions" when method.Name is "TransactionCountInWrite" or "TransactionStateInWrite":return this.Expression(arguments[0]);
                case "AggregateFunctions":return this.Aggregate(method,arguments);
                case "SqlArithmetic":return this.Arithmetic(method,arguments);
                case "ConversionFunctions":return this.Conversion(call,method,arguments);
                case "SqlTemporal":return this.Temporal(method,arguments);
                case "SqlCompare" when method.Name=="In"&&arguments is [var members]&&this.Membership(members) is{} membership:return membership;
                case "SqlLike" when arguments is [var text,var pattern,var lookup,var escape]&&this.CollationOf(lookup) is{} collation:{
                    while(Peel(escape) is CastExpressionSyntax cast){escape=cast.Expression;}
                    return new NativeSqlOperator(method.Name=="IsMatch"?"AnsiLike":"Like",[this.Expression(text),this.Expression(pattern),this.LikeCollation(text,pattern,collation),new NativeConstantExpression(this.ConstantOf(escape))]);
                }
                case "SqlCompare" or "SqlLike" or "SqlSubquery" or "SqlRollup" or "XmlFunctions" or "SqlHierarchyFunctions" or "SqlServerUdtBinary" or "SqlProjection":return null;
                default:return functionNames.TryGetValue(owner+"."+method.Name,out var name)?this.CatalogCall(call,method,name,arguments):null;
            }
        }

        private NativeExpression? Arithmetic(IMethodSymbol method,ExpressionSyntax[] arguments){
            switch(method.Name){
                case "Fit":{
                    var type=FormattableString.Invariant($"decimal({this.NumberOf(arguments[1])},{this.NumberOf(arguments[2])})");
                    var value=arguments[0];
                    if(this.Function(value,"ConversionFunctions") is{Name:"StringToDecimal" or "ToDecimal",Arguments:[var read,..]}){return To(type,this.Expression(read));}
                    value=this.Unwiden(value,SpecialType.System_Decimal);
                    if(this.Function(value,"ConversionFunctions") is{Name:"BitToInteger",Arguments:[var bit]}){value=bit;}
                    // 桁を決めた掛け算は、SQL の型の決まりで計算する。
                    if(this.Function(value,"SqlArithmetic") is{Name:"Multiply",Arguments:[var first,var second]}){return To(type,Calculated("Multiply",first,second));}
                    return To(type,this.Expression(value));
                }
                case "FitTruncated":
                    return To(this.NumberOf(arguments[1])==10?"smallmoney":"money",Call("ROUND",this.Expression(arguments[0]),new NativeConstantExpression(4),new NativeConstantExpression(1)));
                case "Multiply" when this.IsOpenMultiply(arguments[0],arguments[1]):return Calculated(NativeSqlOperator.OpenMultiply,arguments[0],arguments[1]);
                case "Add" or "Subtract" or "Multiply" or "Divide" or "Modulo":return Calculated(method.Name,arguments[0],arguments[1]);
                case "Negate":return new NativeUnaryExpression("-",this.Expression(arguments[0]));
                default:return null;
            }

            NativeSqlOperator Calculated(string name,ExpressionSyntax a,ExpressionSyntax b){
                // 整数と decimal の計算では、SQL が整数を decimal へ広げる。両方が広げた形なら、もともと decimal と書かれていた。
                var (left,right)=(this.WidenedInteger(a),this.WidenedInteger(b));
                if(left is not null&&right is not null){(left,right)=(null,null);}
                return new(name,[this.Expression(left??a),this.Expression(right??b)]);
            }
        }
        private ExpressionSyntax? WidenedInteger(ExpressionSyntax value){
            if(this.Function(value,"SqlArithmetic") is not{Name:"Fit",Arguments:[var input,var precision,_]}||this.NumberOf(precision)!=38){return null;}
            var integer=this.Unwiden(input,SpecialType.System_Decimal);
            return ReferenceEquals(integer,Peel(input))?null:integer;
        }

        private NativeExpression? Conversion(InvocationExpressionSyntax call,IMethodSymbol method,ExpressionSyntax[] arguments){
            var value=arguments[0];
            switch(method.Name){
                case "ToMoney":{
                    var type=this.ConstantOf(arguments[1]) is true?"smallmoney":"money";
                    if(this.Function(value,"ConversionFunctions") is{Name:"StringToDecimal" or "ToDecimal",Arguments:[var read,..]}){return To(type,this.Expression(read));}
                    return To(type,this.Expression(this.Unwiden(value,SpecialType.System_Decimal)));
                }
                case "ToInteger" or "MoneyToInteger":{
                    var type=this.TextOf(arguments[3]);
                    if(type is not("tinyint" or "smallint" or "int" or "bigint")){return null;}
                    var integer=Peel(value);
                    if(integer is CastExpressionSyntax wide&&this.Function(wide.Expression,"ConversionFunctions") is{Name:"StringToInt64",Arguments:[var digits]}){return To(type,this.Expression(digits));}
                    integer=this.Unwiden(this.Unwiden(integer,SpecialType.System_Decimal),SpecialType.System_Int32);
                    var number=this.Expression(integer);
                    return To(type,method.Name=="ToInteger"?number:this.Typed(this.ConstantOf(arguments[4]) is true?"smallmoney":"money",number));
                }
                case "StringToInt32" or "BitToInteger":return To("int",this.Expression(value));
                case "StringToInt64":return To("bigint",this.Expression(value));
                case "StringToDouble":return To("float",this.Expression(value));
                case "StringToTime":return To(FormattableString.Invariant($"time({this.NumberOf(arguments[1])})"),this.Expression(value),arguments.Length>2&&this.NumberOf(arguments[2]) is var clockStyle&&clockStyle!=0?clockStyle:null);
                case "StringToGuid":return To("uniqueidentifier",this.Expression(value));
                case "StringToBit":return To("bit",this.Expression(value));
                case "ToBit":return To("bit",this.Expression(this.Unwiden(value,SpecialType.System_Decimal)));
                case "StringToBinary":return To("varbinary(max)",this.Expression(value) is var text&&this.ConstantOf(arguments[1]) is true?this.Typed("nvarchar(max)",text):this.Typed("varchar(max)",text));
                case "IntegerToString":return To(Sized("varchar",this.NumberOf(arguments[1])),this.Expression(value));
                case "IntegerToUnicodeString":return To(Sized("nvarchar",this.NumberOf(arguments[1])),this.Expression(value));
                case "TruncateAnsi":return this.ToText(Sized("varchar",this.NumberOf(arguments[1])),value);
                case "TruncateUnicode" or "Truncate":return this.ToText(Sized("nvarchar",this.NumberOf(arguments[1])),value);
                case "FixedAnsi":return this.ToText(Sized("char",this.NumberOf(arguments[1])),value);
                case "FixedUnicode":return this.ToText(Sized("nchar",this.NumberOf(arguments[1])),value);
                case "DecimalToString" when arguments is [_,_,var type,var length]:return To(Sized(this.TextOf(type),this.NumberOf(length)),this.Expression(value));
                case "MoneyToString" when arguments is [_,var style,var source,var type,var length]:
                    return To(Sized(this.TextOf(type),this.NumberOf(length)),this.Typed(this.TextOf(source),this.Expression(value)),this.StyleOf(style));
                case "FloatToString" when arguments is [_,var style,var type,var length]:return To(Sized(this.TextOf(type),this.NumberOf(length)),this.Expression(value),this.StyleOf(style));
                case "GuidToString" when arguments is [_,var type,var length]:return To(Sized(this.TextOf(type),this.NumberOf(length)),this.Expression(value));
                case "BitToString" or "MoneyToString" or "DecimalToString" or "FloatToString" or "GuidToString" or "BinaryToString" or "DateTimeToString":return this.ToText("nvarchar(max)",call);
                default:return null;
            }
        }
        // 型が分かっている値はそのまま、分からない値は変換してから使う。
        private NativeExpression Typed(string type,NativeExpression value)=>value is NativeColumnExpression||this.NaturalType(value)==type?value:To(type,value);
        private int? StyleOf(ExpressionSyntax style)=>this.NumberOf(style) is var number&&number!=0?number:null;
        // 数や日付を文字にする関数を長さの関数が包んでいれば、合わせて1つの変換にする。
        private NativeExpression ToText(string type,ExpressionSyntax value){
            if(this.Function(value,"ConversionFunctions") is not{} source){
                var text=this.Expression(value);
                var whole=this.Widened(text,type);
                return ReferenceEquals(whole,text)?To(type,text):whole;
            }
            // 数や識別子を短い型へ変換すると SQL はエラーになるので、文字にしてから切る C# は、2つの変換のまま書く。型と長さを渡した物は、それだけで1つの変換になる。
            var arguments=source.Arguments;
            if(source.Name is "DecimalToString" or "MoneyToString" or "FloatToString" or "GuidToString"&&(type!="nvarchar(max)"||arguments.Length>2)){return To(type,this.Expression(value));}
            switch(source.Name){
                case "BitToString" or "GuidToString":return To(type,this.Expression(arguments[0]));
                case "DecimalToString":return To(type,this.Expression(arguments[0]));
                case "MoneyToString":{
                    var money=this.Expression(arguments[0]);
                    if(this.NaturalType(money) is not("money" or "smallmoney")){money=this.Typed("money",money);}
                    return To(type,money,this.StyleOf(arguments[1]));
                }
                case "FloatToString":return To(type,this.Expression(arguments[0]),this.StyleOf(arguments[1]));
                case "DateTimeToString":{
                    var date=this.Expression(arguments[0]);
                    if(this.IsDayStart(arguments[0])&&date is NativeSqlConversion{Operand:var day}){
                        // 書式は、日付の型で決まる。
                        date=this.Symbol(arguments[1])?.Name switch{
                            "Date"=>day,"DateTime"=>To("datetime",day),"SmallDateTime"=>To("smalldatetime",day),
                            _=>To(FormattableString.Invariant($"datetime2({(arguments.Length>3?this.NumberOf(arguments[3]):7)})"),day)
                        };
                    }
                    return To(type,date,this.StyleOf(arguments[2]));
                }
                case "BinaryToString":{
                    // 文字の種類で、バイト列の読み方が変わる。
                    var text=this.ConstantOf(arguments[1]) is true?type:type.TrimStart('n');
                    return this.CollationOf(arguments[2]) is{} collation?Collated(To(text,this.Expression(arguments[0])),collation):throw Unexpected(value);
                }
                default:return To(type,this.Expression(value));
            }
        }

        private NativeExpression? Temporal(IMethodSymbol method,ExpressionSyntax[] arguments){
            var value=Peel(arguments[0]);
            if(method.Name=="FromDateOnly"){return this.Expression(value);}
            if(method.Name=="ToDateOnly"){
                if(this.Function(value,"SqlTemporal") is{Name:"FromDateOnly",Arguments:[var dateOnly]}){return this.Expression(dateOnly);}
                var date=this.Expression(value);
                return this.NaturalType(date)=="date"||this.TypeOf(value)?.Name=="date"?date:To("date",date);
            }
            var type=method.Name switch{
                "ToDateTime"=>"datetime","ToSmallDateTime"=>"smalldatetime","ToDate"=>"date",
                "ToDateTime2"=>FormattableString.Invariant($"datetime2({this.NumberOf(arguments[1])})"),
                "ToTime"=>FormattableString.Invariant($"time({this.NumberOf(arguments[1])})"),_=>null
            };
            if(type is null){return null;}
            if(this.Function(value,"ConversionFunctions") is{Name:"StringToDateTime",Arguments:[_,var text,var style,..]}){
                return To(type,this.Expression(text),this.NumberOf(style) is var number&&number!=0?number:null);
            }
            while(value is CastExpressionSyntax cast){value=Peel(cast.Expression);}
            var read=this.Expression(value);
            // 関数が元から返す型なら、変換を書かない。
            var natural=this.Function(value,"DateAndTimeFunctions")?.Name switch{
                "GetDate" or "GetUtcDate" or "DateTimeFromParts"=>"datetime","SysDateTime" or "SysUtcDateTime"=>"datetime2(7)","DateFromParts" or "EoMonth"=>"date",_=>null
            };
            return natural==type||value is not InvocationExpressionSyntax&&this.NaturalType(read)==type?read:To(type,read);
        }

        // 値 IN (副問い合わせ)
        private NativeExpression? Membership(ExpressionSyntax members){
            if(Peel(members) is not InvocationExpressionSyntax{ArgumentList.Arguments:[var source,{Expression:LambdaExpressionSyntax{ExpressionBody:{} test} lambda}]} select
                ||this.Symbol(select) is not IMethodSymbol{IsStatic:true,Name:"Select"} method||method.ContainingType.ToDisplayString()!=EnumerableType
                ||this.Function(test,"SqlCompare") is not{Name:"Equal",Arguments:[var compare]}){return null;}
            var parts=this.Function(compare,"SqlCompare")??this.Function(compare,"SqlHierarchyFunctions");
            if(parts is not{Name:"Compare",Arguments:[var value,var item,..var lookup]}){return null;}
            var outside=this.Expression(value);
            if(lookup is [var collation]){outside=Collated(outside,this.CollationOf(collation)??throw Unexpected(collation));}
            var query=this.SqlSubquerySource(source.Expression);
            var inside=this.InSubquery(()=>this.WithRow(lambda,()=>this.Expression(item)));
            return new NativeSqlOperator("InQuery",[outside,new NativeScalarQuery(query with{Stages=query.Stages.Add(new NativeSelect([new("Value",inside)]))})]);
        }
        private T InSubquery<T>(Func<T> read){
            this.subqueryRows.Add(this.activeRow);
            try{return read();}finally{this.subqueryRows.RemoveAt(this.subqueryRows.Count-1);}
        }

        // ---- 集約 ----
        private bool IsGroup(ExpressionSyntax rows){
            if(this.Symbol(rows) is not{} group||!this.groupRows.TryGetValue(group,out var row)){return false;}
            if(SymbolEqualityComparer.Default.Equals(this.activeRow,row)){return true;}
            throw new Unsupported("NATIVE_SQL_SUBQUERY","まとめた行の集まりを、ここからは SQL で集約できません。",rows);
        }
        private NativeScalarQuery Aggregated(ExpressionSyntax rows,NativeExpression aggregate){
            var query=this.SqlSubquerySource(rows);
            // まとめた組を数えるときは、1つの組を1行にした表を数える。そのまま数えると、組ごとの行の数になる。
            if(Grouping(query) is not null){
                if(aggregate is not NativeGroupedAggregate{Operand:null}){throw new Unsupported("NATIVE_SQL_SUBQUERY","まとめた組の集まりは、組の数だけを SQL で数えられます。ほかの集約は、組ごとの値を Select で選んでから書いてください。",rows);}
                query=query with{Stages=query.Stages.Add(new NativeSelect([new("Value",new NativeConstantExpression(1))]))};
            }
            return new(query with{Stages=query.Stages.Add(new NativeSelect([new("Value",aggregate)]))});
        }
        private NativeExpression? Aggregate(IMethodSymbol method,ExpressionSyntax[] arguments){
            var source=Peel(arguments[0]);
            var distinct=false;
            if(source is InvocationExpressionSyntax{ArgumentList.Arguments:[var all]} unique&&this.Symbol(unique) is IMethodSymbol{Name:"Distinct"}){
                distinct=true;
                source=Peel(all.Expression);
            }
            if(source is not InvocationExpressionSyntax{ArgumentList.Arguments:[var rows,{Expression:LambdaExpressionSyntax{ExpressionBody:{} value} lambda}]} select
                ||this.Symbol(select) is not IMethodSymbol{IsStatic:true,Name:"Select"}){return null;}
            value=Peel(value);
            string? collation=null;
            // 重複を除いて数える文字は、照合順序で同じものを1つにまとめる鍵にしてある。
            if(value is InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax{Name.Identifier.ValueText:"GroupKey"} key,ArgumentList.Arguments:[var text]}&&this.CollationOf(key.Expression) is{} keyed){
                (value,collation)=(text.Expression,keyed);
            }
            if(method.Name is "Min" or "Max"&&arguments.Length==2){collation=this.CollationOf(arguments[1]);}
            NativeExpression Operand()=>this.WithRow(lambda,()=>this.AggregateOperand(value) is var read&&collation is null?read:Collated(read,collation));
            NativeExpression Create(NativeExpression operand)=>method.Name=="StringAgg"?Call("STRING_AGG",operand,this.Expression(arguments[1]))
                :new NativeGroupedAggregate(method.Name.ToUpperInvariant(),operand,distinct);
            if(method.Name is not("Count" or "Sum" or "Avg" or "Min" or "Max" or "StringAgg")){return null;}
            return this.IsGroup(rows.Expression)?Create(Operand()):this.Aggregated(rows.Expression,Create(this.InSubquery(Operand)));
        }

        // ---- 組み込み関数 ----
        private NativeExpression CatalogCall(InvocationExpressionSyntax call,IMethodSymbol method,string name,ExpressionSyntax[] arguments){
            if(call.ArgumentList.Arguments.Any(static argument=>argument.NameColon is not null)){throw Unexpected(call);}
            var values=ImmutableArray.CreateBuilder<NativeExpression>();
            string? collation=null;
            var text=-1;
            var indexes=owner(method) is "StringFunctions" or "DateAndTimeFunctions";
            for(var index=0;index<arguments.Length;index++){
                var argument=arguments[index];
                var type=method.Parameters[Math.Min(index,method.Parameters.Length-1)].Type;
                switch(type.ToDisplayString()){
                    case FunctionSpace+"SqlSession":continue;
                    case FunctionSpace+"SqlCollation":collation=this.CollationOf(argument)??throw Unexpected(argument);continue;
                    case FunctionSpace+"SqlDatePart":
                        values.Add(new NativeSqlOperator("Keyword",[new NativeConstantExpression(((MemberAccessExpressionSyntax)argument).Name.Identifier.ValueText switch{
                            "IsoWeek"=>"iso_week",var part=>part.ToLowerInvariant()
                        })]));
                        continue;
                }
                if(name=="DATALENGTH"&&index==1){
                    // 文字の種類で長さが変わる。変数は、宣言した種類のまま数える。
                    if(this.ConstantOf(argument) is not true){
                        // C# の列は、元が varchar だったかを持たず、nvarchar で書き出す。直してから数える。varchar(max) の長さは bigint になるので、int に戻す。
                        if(values[0] is NativeColumnExpression){return To("int",Call(name,To("varchar(max)",values[0])));}
                        if(values[0] is not NativeParameterExpression){values[0]=To("varchar(8000)",values[0]);}
                    }else if(values[0] is not(NativeParameterExpression or NativeColumnExpression)){values[0]=To("nvarchar(4000)",values[0]);}
                    collation=null;
                    break;
                }
                if(text<0&&type.SpecialType==SpecialType.System_String){text=values.Count;}
                values.Add(this.Expression(indexes&&UnwrapNullable(type).SpecialType==SpecialType.System_Int64?this.Unwiden(argument,SpecialType.System_Int64):argument));
            }
            if(collation is not null&&text>=0){values[text]=Collated(values[text],collation);}
            return Call(name,values.ToImmutable());

            static string owner(IMethodSymbol method)=>method.ContainingType.Name;
        }
    }
}
/// <summary>スカラー関数を、途中で値を返して終える。手続きの RETURN と違い、値は関数の戻り値の型になる。</summary>
internal sealed record NativeScalarReturn(NativeExpression Value):NativeScalarStatement{
    internal override IEnumerable<NativeExpression> OwnExpressions()=>[this.Value];
}
/// <summary>次の文の前に付ける、自分自身を使う WITH。文の行の元(<see cref="NativeQuery.RecursiveCte"/>)にも同じ物がある。書けない製品は、この文で断れる。</summary>
internal sealed record NativeProcedureWith(NativeRecursiveCte Definition):NativeScalarStatement;
/// <summary>始めた時の行を読むカーソルを開く。行は <see cref="NativeProcedureCursorFetch"/> で1行ずつ読む。</summary>
/// <param name="Columns">変数へ読む列の数。後ろに、並べ替えだけに使う値があることがある。</param>
/// <param name="Renewed">同じ名前のカーソルが残っていることがあり、先に消すか。</param>
internal sealed record NativeProcedureCursorOpen(string Name,NativeProcedureRows Rows,int Columns,bool Renewed):NativeScalarStatement;
/// <summary>次の行を変数へ読む。行が無ければ、いまの繰り返しを抜ける。</summary>
internal sealed record NativeProcedureCursorFetch(string Name,ImmutableArray<string> Targets):NativeScalarStatement;
/// <summary>カーソルを閉じて消す。</summary>
internal sealed record NativeProcedureCursorClose(string Name):NativeScalarStatement;
/// <summary>行を1回だけ照合し、行ごとに最初に合った決まりを1つだけ行う。</summary>
internal sealed record NativeProcedureMerge(string Schema,string Table,NativeQuery Source,NativeExpression On,ImmutableArray<NativeMergeRule> Rules):NativeScalarStatement{
    /// <summary>相手の行の列を読む式。</summary>
    internal const string Item="MergeItem";
}
/// <param name="Row">書く表に行があるか。</param>
/// <param name="Item">相手に行があるか。</param>
/// <param name="Action">Update・Delete・Insert のどれか。</param>
internal sealed record NativeMergeRule(bool Row,bool Item,NativeExpression? Test,string Action,ImmutableArray<string> Columns,ImmutableArray<NativeExpression> Values);
/// <summary>手続きの中だけの表を作る。名前が @ で始まれば表の変数、# で始まれば一時表。</summary>
/// <param name="Broken">行がこの条件に合うと、検査に反する。</param>
internal sealed record NativeProcedureWorkTable(string Name,ImmutableArray<NativeProcedureWorkColumn> Columns,ImmutableArray<NativeProcedureWorkKey> Keys,ImmutableArray<NativeExpression> Broken):NativeScalarStatement;
/// <summary>番号を自動で付ける列がある、手続きの中だけの表。知らない製品が番号の列を見落とさないように、別の文にする。</summary>
internal sealed record NativeProcedureNumberedWorkTable(NativeProcedureWorkTable Table,string Column,decimal Start,decimal Step):NativeScalarStatement;
/// <summary>表の型から作る表の変数。手続きへ渡せるように、型の名前で宣言する。</summary>
/// <param name="Table">列とキーを書き下した、同じ形の表。</param>
internal sealed record NativeProcedureTypedWorkTable(NativeScalarStatement Table,string Name,NativeTableType Type):NativeScalarStatement;
/// <summary>行を全部消し、番号を最初の値に戻す TRUNCATE TABLE。</summary>
internal sealed record NativeProcedureTruncate(string Schema,string Table):NativeScalarStatement;
/// <summary>番号を自動で付ける列へ、値を自分で書くかを切り替える。</summary>
internal sealed record NativeProcedureExplicitNumbers(string Schema,string Table,bool Allow):NativeScalarStatement;
internal sealed record NativeProcedureWorkColumn(string Name,string SqlType,bool IsNullable,string? Collation);
internal sealed record NativeProcedureWorkKey(ImmutableArray<string> Columns);
/// <summary>手続きの中だけの表を読むか書く文。その表は、DB の表の一覧には無い。</summary>
internal sealed record NativeProcedureLocal(NativeScalarStatement Statement):NativeScalarStatement{
    /// <summary>次の文が読む表だけを示し、何も書かない IF の条件。</summary>
    internal const string Reads="Reads";
}
/// <summary>手続きの中だけの表を読む式。</summary>
internal sealed record NativeLocalExpression(NativeExpression Expression):NativeExpression;
