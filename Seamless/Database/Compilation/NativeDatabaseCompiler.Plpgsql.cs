using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Seamless.Database.PostgreSql;
using Seamless.Database.Rdbms;

namespace Seamless.Database.Compilation;

/// <summary>PostgreSQL の PL/pgSQL から取り込んだ関数と手続きの本体を、文の流れのまま読み解く部分。</summary>
public sealed partial class NativeDatabaseCompiler{
    private sealed partial class Binding{
        private const string plpgsqlFunctions="Seamless.Database.PostgreSql.PlpgsqlFunctions";

        // 1つの本体を読んでいる間の状態。
        private sealed class Flow(IParameterSymbol? window){
            /// <summary>手続きの、文の窓口の引数。</summary>
            internal readonly IParameterSymbol? Window=window;
            internal readonly List<NativeProcedureColumn> Variables=[];
            internal readonly HashSet<string> Names=new(StringComparer.OrdinalIgnoreCase);
            /// <summary>出力の引数の値を持つ変数と、その引数の名前。</summary>
            internal readonly Dictionary<ISymbol,string> Outputs=new(SymbolEqualityComparer.Default);
            internal readonly Dictionary<string,string> Labels=new(StringComparer.Ordinal);
            /// <summary>行を返す関数の、返す行をためる変数。</summary>
            internal ISymbol? Result;
            internal bool Writes,Begins;
            /// <summary>今の所で、失敗した文が手続きの全体を止める決まりか。通らない所は true のままにする。</summary>
            internal bool Stops=window is null;
            /// <summary>書き込みを取り消せる区間の深さ。</summary>
            internal int Savings;
            /// <summary>名札へ飛ぶ所が、全部、止まる決まりのままか。</summary>
            internal readonly Dictionary<string,bool> Jumps=new(StringComparer.Ordinal);
            /// <summary>外側の繰り返しに入ったときの、止まる決まり。</summary>
            internal readonly Stack<bool> Loops=[];
            // 名前は、変数の目印を付けても PostgreSQL の上限に入る長さにする。
            internal string Unique(string name){
                if(Encoding.UTF8.GetByteCount(name)>50){name="value";}
                var unique=name;
                for(var number=2;!this.Names.Add(unique);number++){unique=FormattableString.Invariant($"{name}_{number}");}
                return unique;
            }
        }
        private Flow? flow;
        /// <summary>文の流れとして読めなかった理由。</summary>
        internal Unsupported? FlowError{get;private set;}
        private bool isOriginRead;
        private bool? isPostgreSql;
        // PostgreSQL から取り込んだ DB か。文字の列の比べ方の決まりか、PostgreSQL の関数の呼び出しから分かる。どちらも無ければ null。
        private bool? IsPostgreSql{
            get{
                if(this.isOriginRead){return this.isPostgreSql;}
                this.isOriginRead=true;
                var collations=new HashSet<string>(StringComparer.Ordinal);
                var calls=false;
                foreach(var node in compilation.SyntaxTrees.SelectMany(tree=>tree.GetRoot(cancellationToken).DescendantNodes())){
                    switch(node){
                        case AttributeSyntax{ArgumentList.Arguments:[{Expression:LiteralExpressionSyntax{Token.Value:string name}}]} attribute when attribute.Name.ToString().EndsWith("Database.Collation",StringComparison.Ordinal):collations.Add(name);break;
                        case IdentifierNameSyntax{Identifier.ValueText:"PostgreSqlFunctions" or "PlpgsqlFunctions"}:calls=true;break;
                    }
                }
                return this.isPostgreSql=collations.Count==0?calls?true:null:collations.Contains("Ordinal")&&collations.All(static name=>name is "Ordinal" or PgType.PaddedCollation);
            }
        }
        private static Unsupported Unknown(SyntaxNode node)=>new("NATIVE_PLPGSQL","この文は、PL/pgSQL の文に戻せません。",node);

        /// <summary>1つの値を返す関数。文の無い関数か、読めない形なら null。</summary>
        internal NativePlpgsql? ScalarFlow(MethodDeclarationSyntax method){
            this.FlowError=null;
            if(method.Body?.Statements is not{Count:>0} statements||this.IsPostgreSql==false||statements[^1] is ReturnStatementSyntax&&statements.SkipLast(1).All(statement=>this.NullExit(statement) is not null)){return null;}
            return this.ReadFlow(null,method.ParameterList,()=>new NativePlpgsql([],this.FlowRange(statements,0,statements.Count)));
        }
        /// <summary>行を返す関数。返す行を1つの変数にためる形でなければ null。</summary>
        internal NativePlpgsql? TableFlow(MethodDeclarationSyntax method,IMethodSymbol symbol){
            this.FlowError=null;
            if(method.Body?.Statements is not{} statements||this.IsPostgreSql==false||this.TableFunctionRow(symbol.ReturnType,out _) is not INamedTypeSymbol row
                ||!statements.Any(statement=>this.ResultList(statement,row) is not null)
                ||row.InstanceConstructors.Where(static constructor=>constructor.Parameters.Length>0&&constructor.DeclaredAccessibility==Accessibility.Public).ToArray() is not [var created]){return null;}
            return this.ReadFlow(null,method.ParameterList,()=>{
                var columns=created.Parameters.Select(parameter=>new NativeProcedureColumn(
                    this.ColumnName(row.GetMembers(parameter.Name).OfType<IPropertySymbol>().SingleOrDefault()??throw Unknown(method.ReturnType)),this.FlowType(parameter.Type,method.ReturnType))).ToImmutableArray();
                this.flow!.Result=statements.Select(statement=>this.ResultList(statement,row)).First(static found=>found is not null);
                return new NativePlpgsql([],this.FlowRange(statements,0,statements.Count)){Columns=columns};
            });
        }
        // var result=new List<行>();
        private ISymbol? ResultList(StatementSyntax statement,ITypeSymbol row)=>statement is LocalDeclarationStatementSyntax{Declaration.Variables:[{Initializer.Value:BaseObjectCreationExpressionSyntax{ArgumentList.Arguments.Count:0}} variable]}
            &&this.Model(variable).GetDeclaredSymbol(variable,cancellationToken) is ILocalSymbol{Type:INamedTypeSymbol{Name:"List",TypeArguments:[var element]}} local&&SymbolEqualityComparer.Default.Equals(element,row)?local:null;
        /// <summary>手続き。読めない形なら null。</summary>
        internal (ImmutableArray<NativeParameter> Parameters,NativePlpgsql Program)? ProcedureFlow(MethodDeclarationSyntax declaration,IMethodSymbol method){
            this.FlowError=null;
            if(declaration.Body is not{} body||this.IsPostgreSql==false||method.ReturnType.SpecialType!=SpecialType.System_Int32){return null;}
            ImmutableArray<NativeParameter> parameters=[];
            var program=this.ReadFlow(method.Parameters[1],declaration.ParameterList,()=>{
                parameters=method.Parameters.Skip(2).Select(parameter=>parameter.IsParams||parameter.RefKind is not(RefKind.None or RefKind.Ref)?throw Unknown(declaration.ParameterList)
                    :new NativeParameter(parameter.Name,TypeName(parameter.Type),IsNullable(parameter.Type,parameter.NullableAnnotation)){
                        SqlServerType=this.FlowType(parameter.Type,declaration.ParameterList),SqlServerName="@"+parameter.Name,IsOutput=parameter.RefKind==RefKind.Ref,DefaultValue=DefaultOf(parameter)
                    }).ToImmutableArray();
                foreach(var assignment in body.DescendantNodes().OfType<AssignmentExpressionSyntax>()){
                    if(this.Symbol(assignment.Left) is not IParameterSymbol{RefKind:RefKind.Ref} output){continue;}
                    if(this.Symbol(assignment.Right) is not ILocalSymbol local||this.flow!.Outputs.TryGetValue(local,out var known)&&known!=output.Name
                        ||this.flow.Outputs.Any(other=>other.Value==output.Name&&!SymbolEqualityComparer.Default.Equals(other.Key,local))){throw Unknown(assignment);}
                    this.flow!.Outputs[local]=output.Name;
                    this.scalarLocals[local]=new NativeParameterExpression(output.Name);
                }
                // 引数を変数と一つにするので、引数を使えるのは、変数の始めの値と、終わりに渡すときだけ。
                foreach(var name in body.DescendantNodes().OfType<IdentifierNameSyntax>()){
                    if(this.Symbol(name) is not IParameterSymbol{RefKind:RefKind.Ref} output||!this.flow!.Outputs.ContainsValue(output.Name)||name.Parent is AssignmentExpressionSyntax set&&set.Left==name){continue;}
                    if(name.Parent is not EqualsValueClauseSyntax{Parent:VariableDeclaratorSyntax declared}||this.Model(declared).GetDeclaredSymbol(declared,cancellationToken) is not{} local||this.flow.Outputs.GetValueOrDefault(local)!=output.Name){throw Unknown(name);}
                }
                var read=this.FlowRange(body.Statements,0,body.Statements.Count);
                if(this.flow!.Writes&&!this.flow.Begins){throw Unknown(body);}
                // 手続きの最後の「終わる」は、書かなくても同じ。
                if(read.LastOrDefault() is NativePlpgsqlReturn){read=read.RemoveAt(read.Length-1);}
                return new NativePlpgsql([],read);
            });
            return program is null?null:(parameters,program);
        }
        private NativePlpgsql? ReadFlow(IParameterSymbol? window,ParameterListSyntax parameters,Func<NativePlpgsql> read){
            this.flow=new(window);
            this.flow.Names.UnionWith(parameters.Parameters.Select(static parameter=>parameter.Identifier.ValueText));
            try{
                var program=read();
                return program with{Variables=[..this.flow.Variables]};
            }catch(Unsupported error){
                // 元が PostgreSQL と分からないときは、今までの理由だけを出す。
                if(this.IsPostgreSql==true){this.FlowError=error;}
                return null;
            }finally{
                this.flow=null;
                this.scalarLocals.Clear();
                this.assignedRows.Clear();
            }
        }

        // ---- 型と変数 ----
        private string FlowType(ITypeSymbol type,SyntaxNode at)=>TypeName(type) switch{
            // 元の製品が分からないときは、どの製品でも同じ値になる型だけにする。
            not("System.Boolean" or "bool" or "Seamless.Database.SqlServer.Types.Bit" or "System.Int16" or "short" or "System.Int32" or "int" or "System.Int64" or "long") when this.IsPostgreSql is null=>throw Unknown(at),
            "System.String" or "string"=>"nvarchar(max)",
            "System.Boolean" or "bool" or "Seamless.Database.SqlServer.Types.Bit"=>"bit",
            "System.Int16" or "short"=>"smallint",
            "System.Int32" or "int"=>"int",
            "System.Int64" or "long"=>"bigint",
            // 桁の決まりが無い小数。
            "System.Decimal" or "decimal"=>"decimal(38,20)",
            "System.Single" or "float"=>"real",
            "System.Double" or "double"=>"float",
            "System.DateOnly"=>"date",
            "System.DateTime"=>"datetime2(6)",
            "System.TimeOnly"=>"time(6)",
            "System.Guid"=>"uniqueidentifier",
            "System.Byte[]" or "byte[]"=>"varbinary(max)",
            "System.DateTimeOffset"=>throw new Unsupported("NATIVE_PLPGSQL","時差の付いた日時(datetimeoffset)は、PostgreSQL では時差が残らないため書けません。",at),
            _=>throw new Unsupported("NATIVE_PLPGSQL","この変数の型は、PL/pgSQL の型に戻せません。 "+type.ToDisplayString(),at)
        };
        private string FlowVariable(ILocalSymbol local,SyntaxNode at)=>this.FlowVariable(local,local.Name,this.FlowType(local.Type,at));
        private string FlowVariable(ILocalSymbol? local,string name,string type){
            var variable=this.flow!.Unique(name);
            this.flow.Variables.Add(new(variable,type));
            if(local is not null){this.scalarLocals.Add(local,new NativeParameterExpression(variable));}
            return variable;
        }
        // 手続きの窓口のメソッドの呼び出しなら、その名前と引数。
        private (string Name,SeparatedSyntaxList<ArgumentSyntax> Arguments)? FlowWindow(SyntaxNode node){
            if(node is ExpressionStatementSyntax statement){node=statement.Expression;}
            return this.flow?.Window is{} window&&node is InvocationExpressionSyntax{Expression:MemberAccessExpressionSyntax access} call
                &&SymbolEqualityComparer.Default.Equals(this.Symbol(access.Expression),window)?(access.Name.Identifier.ValueText,call.ArgumentList.Arguments):null;
        }
        private bool IsFlowMember(ExpressionSyntax value,string name)=>this.flow?.Window is{} window&&value is MemberAccessExpressionSyntax access&&access.Name.Identifier.ValueText==name
            &&SymbolEqualityComparer.Default.Equals(this.Symbol(access.Expression),window);
        private (string Name,SeparatedSyntaxList<ArgumentSyntax> Arguments)? FlowFunction(ExpressionSyntax value)=>this.Plain(value) is InvocationExpressionSyntax call
            &&this.Symbol(call) is IMethodSymbol{IsStatic:true} method&&method.ContainingType.ToDisplayString()==plpgsqlFunctions?(method.Name,call.ArgumentList.Arguments):null;
        // 読んでいる行の値と、最後に付けた番号と、行が入っているか分からない変数。
        private NativeExpression? FlowExpression(ExpressionSyntax expression){
            if(this.flow is null){return null;}
            if(this.assignedRows.Count!=0&&RowItem(expression) is{Index:>=0,Row:IdentifierNameSyntax name} read&&this.Symbol(name) is{} symbol
                &&this.assignedRows.TryGetValue(symbol,out var values)&&read.Index<values.Length){return values[read.Index];}
            if(this.IsFlowMember(expression,"ScopeIdentity")){return new NativeSqlOperator("Function",[new NativeConstantExpression("SCOPE_IDENTITY")]);}
            if(expression is not InvocationExpressionSyntax||this.FlowFunction(expression) is not var (called,arguments)){return null;}
            if(called=="Read"&&arguments.Count==3){
                return new NativeSqlOperator(NativeSqlOperator.PostgreSql+called,[this.FlowValue(arguments[0].Expression),new NativeConstantExpression(this.TextOf(arguments[1].Expression)),this.Expression(arguments[2].Expression)]);
            }
            throw called=="Now"?new Unsupported("NATIVE_PLPGSQL","取引の始まりの日時は、時差の付いた日時(datetimeoffset)のため、まだ PostgreSQL へは書けません。",expression):Unknown(expression);
        }
        private NativeExpression FlowValue(ExpressionSyntax expression){
            var value=this.Expression(expression);
            return IsPredicate(value)?new NativeSqlOperator("Case",[value,new NativeConstantExpression(true),new NativeConstantExpression(false)]):value;
        }
        private NativeExpression FlowTest(ExpressionSyntax condition){
            if(this.ConstantOf(condition) is bool known){
                return new NativeBinaryExpression(known?"==":"!=",new NativeConstantExpression(1),new NativeConstantExpression(1));
            }
            return this.Condition(condition);
        }

        // ---- 文 ----
        private ImmutableArray<NativeScalarStatement> FlowBody(StatementSyntax statement)=>statement is BlockSyntax block?this.FlowRange(block.Statements,0,block.Statements.Count):this.FlowRange([statement],0,1);
        // goto の行き先の名札は、goto を含む文から名札の前までを、名前の付いた区間にする。goto は、その区間を抜ける文になる。
        private ImmutableArray<NativeScalarStatement> FlowRange(IReadOnlyList<StatementSyntax> statements,int start,int end){
            var result=ImmutableArray.CreateBuilder<NativeScalarStatement>();
            for(var place=end-1;place>=start;place--){
                if(statements[place] is not LabeledStatementSyntax label){continue;}
                var first=First(label,place);
                if(first<0){continue;}
                // 途中にある別の名札の区間も、丸ごと入るようにする。
                for(var inner=place-1;inner>first;inner--){
                    if(statements[inner] is LabeledStatementSyntax other&&First(other,inner) is>=0 and var earlier&&earlier<first){
                        first=earlier;
                        inner=place;
                    }
                }
                var name=this.flow!.Unique(label.Identifier.ValueText);
                this.flow.Labels[label.Identifier.ValueText]=name;
                this.flow.Jumps[name]=true;
                result.AddRange(this.FlowRange(statements,start,first));
                result.Add(new NativePlpgsqlLabel(name,this.FlowRange(statements,first,place)));
                this.flow.Stops&=this.flow.Jumps[name];
                result.AddRange(this.FlowRange([label.Statement],0,1));
                result.AddRange(this.FlowRange(statements,place+1,end));
                return result.ToImmutable();
            }
            for(var index=start;index<end;index++){
                var statement=statements[index];
                while(statement is LabeledStatementSyntax unused){statement=unused.Statement;}
                switch(statement){
                    case EmptyStatementSyntax:break;
                    case BlockSyntax block:result.AddRange(this.FlowBody(block));break;
                    case LocalDeclarationStatementSyntax{Declaration.Variables:[{Initializer.Value:{} initial} variable]}:{
                        var local=(ILocalSymbol)this.Model(variable).GetDeclaredSymbol(variable,cancellationToken)!;
                        if(SymbolEqualityComparer.Default.Equals(local,this.flow!.Result)){break;}
                        if(this.flow.Outputs.TryGetValue(local,out var output)){
                            // 出力の引数は、変数を通さずに、じかに使う。
                            if(this.Symbol(initial) is not IParameterSymbol parameter||parameter.Name!=output){this.FlowSet(output,initial,result);}
                            break;
                        }
                        this.FlowSet(this.FlowVariable(local,variable),initial,result);
                        break;
                    }
                    case IfStatementSyntax branch:{
                        // 取引を終えられるかの確かめ。PostgreSQL では、COMMIT と ROLLBACK が自分で確かめる。
                        if(branch.Condition is BinaryExpressionSyntax guard&&this.IsFlowMember(guard.Left,"TransactionCount")){
                            if(branch.Else is not null||index+2>=end||this.FlowWindow(statements[index+1])?.Name is not("CommitTransaction" or "RollbackTransaction")||this.FlowWindow(statements[index+2])?.Name!="BeginTransaction"){throw Unknown(branch);}
                            break;
                        }
                        NativeExpression condition;
                        if(branch.Condition is BinaryExpressionSyntax{RawKind:(int)SyntaxKind.EqualsExpression} empty&&this.FlowCounted(empty.Left,result)){
                            if(this.ConstantOf(empty.Right) is not 0){throw Unknown(branch);}
                            var count=this.FlowVariable(null,"count","int");
                            result.Add(new NativePlpgsqlCount(count,false));
                            condition=new NativeBinaryExpression("==",new NativeParameterExpression(count),new NativeConstantExpression(0));
                        }else{condition=this.FlowTest(branch.Condition);}
                        var before=this.flow!.Stops;
                        var then=this.FlowBody(branch.Statement);
                        var stops=this.flow.Stops;
                        this.flow.Stops=before;
                        result.Add(new NativeScalarIf(condition,then,branch.Else is{} otherwise?this.FlowBody(otherwise.Statement):[]));
                        this.flow.Stops&=stops;
                        break;
                    }
                    case WhileStatementSyntax loop:result.Add(new NativeProcedureWhile(this.FlowTest(loop.Condition),this.FlowLoopBody(loop.Statement)));break;
                    case ForEachStatementSyntax loop:result.Add(this.FlowLoop(loop));break;
                    case BreakStatementSyntax or ContinueStatementSyntax:
                        if(this.flow!.Loops.Peek()&&!this.flow.Stops){throw Unknown(statement);}
                        this.flow.Stops=true;
                        result.Add(new NativeProcedureLoopExit(statement is ContinueStatementSyntax));
                        break;
                    case GotoStatementSyntax{Expression:IdentifierNameSyntax target}:
                        var jumped=this.flow!.Labels.GetValueOrDefault(target.Identifier.ValueText)??throw Unknown(statement);
                        this.flow.Jumps[jumped]&=this.flow.Stops;
                        this.flow.Stops=true;
                        result.Add(new NativePlpgsqlLeave(jumped));
                        break;
                    case ReturnStatementSyntax{Expression:{} returned}:
                        if(this.flow!.Window is not null){this.FlowLeave(statements,ref index,end,result);}
                        else if(this.flow.Result is{} rows){
                            if(!SymbolEqualityComparer.Default.Equals(this.Symbol(returned),rows)&&this.EnumerableCall(this.Plain(returned)) is not{Name:"Empty"}){throw Unknown(statement);}
                            result.Add(new NativePlpgsqlReturn(null));
                        }else{result.Add(new NativePlpgsqlReturn(this.FlowValue(returned)));}
                        break;
                    case ThrowStatementSyntax{Expression:null}:
                        result.Add(new NativePlpgsqlRaise(null,null));
                        this.flow!.Stops=true;
                        break;
                    case ThrowStatementSyntax{Expression:{} thrown}:
                        result.Add(this.FlowFunction(thrown) switch{
                            ("Raise",[var message])=>new NativePlpgsqlRaise(null,this.Expression(message.Expression)),
                            ("CaseNotFound",_)=>new NativePlpgsqlRaise("case_not_found",new NativeConstantExpression("case not found")),
                            ("MissingReturn",_)=>new NativePlpgsqlRaise("function_executed_no_return_statement",new NativeConstantExpression("control reached end of function without RETURN")),
                            _=>throw Unknown(statement)
                        });
                        this.flow!.Stops=true;
                        break;
                    case TryStatementSyntax{Finally:null} guarded:result.Add(this.FlowTry(guarded,null));break;
                    case ExpressionStatementSyntax{Expression:AssignmentExpressionSyntax{RawKind:(int)SyntaxKind.SimpleAssignmentExpression} assignment}:
                        // PostgreSQL は、失敗した文でいつも止まる。止まらない決まりにするのは、書き込みを取り消せる区間だけ。
                        if(this.IsFlowMember(assignment.Left,"StopOnError")){
                            if(this.ConstantOf(assignment.Right) is not true){throw Unknown(statement);}
                            this.flow!.Stops=true;
                            break;
                        }
                        if(this.Symbol(assignment.Left) is IParameterSymbol{RefKind:RefKind.Ref}){
                            this.FlowLeave(statements,ref index,end,result);
                            break;
                        }
                        this.FlowSet(this.FlowTarget(assignment.Left),assignment.Right,result);
                        break;
                    case ExpressionStatementSyntax{Expression:InvocationExpressionSyntax call}:
                        if(this.FlowCounted(call,result)){break;}
                        if(this.FlowWindow(call) is not var (name,arguments)){throw Unknown(statement);}
                        switch(name,arguments.Count){
                            case ("SuppressRowCountNotification",0):break;
                            case ("BeginTransaction",0) when !this.flow!.Begins&&!this.flow.Writes&&statement.Parent?.Parent is MethodDeclarationSyntax:this.flow.Begins=true;break;
                            case ("CommitTransaction" or "RollbackTransaction",0) when index+1<end&&this.FlowWindow(statements[index+1])?.Name=="BeginTransaction":
                                result.Add(new NativePlpgsqlEndTransaction(name=="CommitTransaction"));
                                index++;
                                break;
                            case ("CommitTransaction",0):this.FlowLeave(statements,ref index,end,result);break;
                            case ("SaveTransaction",1) when index+2<end&&statements[index+1] is ExpressionStatementSyntax{Expression:AssignmentExpressionSyntax off}&&this.IsFlowMember(off.Left,"StopOnError")&&this.ConstantOf(off.Right) is false
                                &&statements[index+2] is TryStatementSyntax{Finally:null} saved:
                                result.Add(this.FlowTry(saved,this.TextOf(arguments[0].Expression)));
                                index+=2;
                                break;
                            case ("Throw",3) when this.ConstantOf(arguments[0].Expression) is SqlRaised:
                                result.Add(new NativePlpgsqlRaise(null,this.Expression(arguments[1].Expression)));
                                this.flow!.Stops=true;
                                break;
                            case ("Print",1):result.Add(new NativePlpgsqlNotice(this.Expression(arguments[0].Expression)));break;
                            case ("Execute",>=2):{
                                var received=new Dictionary<int,string>();
                                for(;index+1<end&&this.FlowOutput(statements[index+1]) is var (target,position);index++){received.Add(position,target);}
                                result.Add(this.FlowExecute(call,arguments,received));
                                break;
                            }
                            default:throw Unknown(statement);
                        }
                        break;
                    default:throw Unknown(statement);
                }
            }
            return result.ToImmutable();

            int First(LabeledStatementSyntax label,int before){
                for(var index=start;index<before;index++){
                    if(statements[index].DescendantNodesAndSelf().OfType<GotoStatementSyntax>().Any(jump=>jump.Expression is IdentifierNameSyntax name&&name.Identifier.ValueText==label.Identifier.ValueText)){return index;}
                }
                return -1;
            }
        }
        // 手続きの終わり。取引を確定し、出力の引数を全部渡して、0 を返す。この間に、ほかの文は入らない。
        private void FlowLeave(IReadOnlyList<StatementSyntax> statements,ref int index,int end,ImmutableArray<NativeScalarStatement>.Builder result){
            var first=statements[index];
            var committed=this.FlowWindow(first)?.Name=="CommitTransaction";
            if(committed){index++;}
            var given=new HashSet<string>(StringComparer.Ordinal);
            for(;index<end&&statements[index] is ExpressionStatementSyntax{Expression:AssignmentExpressionSyntax assignment}&&this.Symbol(assignment.Left) is IParameterSymbol{RefKind:RefKind.Ref} output;index++){given.Add(output.Name);}
            if(index>=end||statements[index] is not ReturnStatementSyntax{Expression:{} returned}||this.ConstantOf(returned) is not 0||this.flow!.Begins!=committed||!this.flow.Stops||!given.SetEquals(this.flow.Outputs.Values)){throw Unknown(first);}
            result.Add(new NativePlpgsqlReturn(null));
        }
        private ImmutableArray<NativeScalarStatement> FlowLoopBody(StatementSyntax body){
            var before=this.flow!.Stops;
            this.flow.Loops.Push(before);
            var statements=this.FlowBody(body);
            this.flow.Loops.Pop();
            if(before&&!this.flow.Stops){throw Unknown(body);}
            this.flow.Stops=before;
            return statements;
        }
        // 失敗した文の後へ進んでしまう所では、読み書きの文を PostgreSQL の文にできない。
        private void FlowGuard(SyntaxNode at){
            if(!this.flow!.Stops&&this.flow.Savings==0){throw Unknown(at);}
        }
        // RAISE EXCEPTION のエラーの番号。
        private const int SqlRaised=50000;
        private string FlowTarget(ExpressionSyntax target)=>this.Symbol(target) switch{
            ILocalSymbol local when this.scalarLocals.GetValueOrDefault(local) is NativeParameterExpression variable=>variable.Name,
            IParameterSymbol{RefKind:RefKind.None} parameter=>parameter.Name,
            _=>throw Unknown(target)
        };
        private void FlowSet(string target,ExpressionSyntax value,ImmutableArray<NativeScalarStatement>.Builder result){
            if(this.FlowCounted(value,result)){
                result.Add(new NativePlpgsqlCount(target,false));
                return;
            }
            if(value is BinaryExpressionSyntax{RawKind:(int)SyntaxKind.GreaterThanExpression} any&&this.FlowCounted(any.Left,result)){
                if(this.ConstantOf(any.Right) is not 0){throw Unknown(value);}
                result.Add(new NativePlpgsqlCount(target,true));
                return;
            }
            if(this.FlowFunction(value) is("NotNull",[var name,var given])){
                // 元の変数を変えずに止まるように、別の変数で確かめてから入れる。
                var type=this.Model(given.Expression).GetTypeInfo(given.Expression,cancellationToken).Type??throw Unknown(value);
                var tested=this.FlowVariable(null,"given",this.FlowType(type,value));
                var variable=new NativeParameterExpression(tested);
                result.Add(new NativeScalarSet(tested,this.FlowValue(given.Expression)));
                result.Add(new NativeScalarIf(new NativeSqlOperator("IsNull",[variable]),[new NativePlpgsqlRaise("null_value_not_allowed",
                    new NativeConstantExpression($"null value cannot be assigned to variable \"{this.TextOf(name.Expression)}\" declared NOT NULL"))],[]));
                result.Add(new NativeScalarSet(target,variable));
                return;
            }
            result.Add(new NativeScalarSet(target,this.FlowValue(value)));
        }
        /// <summary>行を読み書きして、その数を返す呼び出しなら、文にして足す。</summary>
        private bool FlowCounted(ExpressionSyntax value,ImmutableArray<NativeScalarStatement>.Builder result){
            if(this.FlowWindow(value) is var (name,arguments)){
                if(name is "Insert" or "UpdateWhere" or "DeleteWhere" or "Assign"){this.FlowGuard(value);}
                switch(name,arguments.Count){
                    case ("Insert",4):result.Add(this.Insert(this.WrittenTable(arguments),arguments[2],arguments[3].Expression));break;
                    case ("UpdateWhere",>=4):result.Add(this.Update(arguments));break;
                    case ("DeleteWhere",3):{
                        var table=this.WrittenTable(arguments);
                        result.Add(new NativeProcedureDelete(table.Schema,table.Name,this.RowPredicate(arguments[2].Expression)));
                        break;
                    }
                    case ("Assign",2):
                        result.Add(this.FlowRead(arguments));
                        return true;
                    default:return false;
                }
                this.flow!.Writes=true;
                return true;
            }
            switch(value is InvocationExpressionSyntax?this.FlowFunction(value):null){
                case ("Assign",{Count:2} items):result.Add(this.FlowRead(items));return true;
                case ("Count",[var rows]):result.Add(new NativePlpgsqlPerform(this.FlowRows(rows.Expression).Rows));return true;
                case ("Append",[var list,var rows]) when SymbolEqualityComparer.Default.Equals(this.Symbol(list.Expression),this.flow!.Result):
                    result.Add(new NativePlpgsqlReturnRows(this.FlowRows(rows.Expression).Rows));
                    return true;
                default:return false;
            }
        }
        private NativePlpgsqlRead FlowRead(SeparatedSyntaxList<ArgumentSyntax> arguments){
            if(arguments[1].Expression is not LambdaExpressionSyntax{Block:{} block} lambda||Parameters(lambda) is not [var parameter]
                ||this.Model(parameter).GetDeclaredSymbol(parameter,cancellationToken) is not{} row){throw Unknown(arguments[1]);}
            var (rows,strict)=this.FlowRows(arguments[0].Expression);
            var name=this.flow!.Unique(row.Name);
            return new(name,rows,strict,this.WithFlowRow(row,name,rows,()=>this.FlowBody(block)));
        }
        private T WithFlowRow<T>(ISymbol row,string name,NativeProcedureRows rows,Func<T> read){
            this.assignedRows.Add(row,[..rows.Items.Select((_,index)=>new NativeParameterExpression(FormattableString.Invariant($"{name}.{index+1}")))]);
            try{return read();}finally{this.assignedRows.Remove(row);}
        }
        // 全部読み終えた行の並び。1行だけ使うための Take は、書き手が付け直す。
        private (NativeProcedureRows Rows,bool IsStrict) FlowRows(ExpressionSyntax value){
            var strict=false;
            value=this.Plain(value);
            while(value is InvocationExpressionSyntax{ArgumentList.Arguments:[var inner,..]}){
                if(this.FlowFunction(value) is{Name:"First" or "Single"} limit){strict|=limit.Name=="Single";}
                else if(this.EnumerableCall(value) is not{} method||!(method.Name=="ToArray"||method is{Name:"Take",Arguments:[_,var count]}&&this.ConstantOf(count) is 1 or 2)){break;}
                value=this.Plain(inner.Expression);
            }
            if(value is MemberAccessExpressionSyntax{Name.Identifier.ValueText:"Rows",Expression:{} described}&&this.ResultParts(described) is var (_,inside)){value=this.Plain(inside);}
            if(value is InvocationExpressionSyntax call&&this.Symbol(call) is IMethodSymbol{Name:"Select" or "Concat"}){return (this.Rows(value),strict);}
            var query=this.Query(value);
            return (new(query,[..(query.Stages.OfType<NativeSelect>().LastOrDefault()??throw Unknown(value)).Columns.Select(static column=>new NativeColumnExpression(column.Name))]),strict);
        }
        private NativeScalarStatement FlowLoop(ForEachStatementSyntax loop){
            var local=(ILocalSymbol)this.Model(loop).GetDeclaredSymbol(loop,cancellationToken)!;
            var name=this.flow!.Unique(local.Name);
            if(this.FlowFunction(loop.Expression) is("Range",[var from,var to,var step,var reverse])){
                if(this.ConstantOf(reverse.Expression) is not bool isReverse){throw Unknown(loop.Expression);}
                this.scalarLocals.Add(local,new NativeParameterExpression(name));
                return new NativePlpgsqlForRange(name,this.Expression(from.Expression),this.Expression(to.Expression),this.Expression(step.Expression),isReverse,this.FlowLoopBody(loop.Statement));
            }
            // 手続きでは、繰り返しの中の書き込みが見えないように、先に全部を読み終えた形だけにする。
            if(this.flow.Window is not null&&this.EnumerableCall(this.Plain(loop.Expression)) is not{Name:"ToArray"}){throw Unknown(loop.Expression);}
            var rows=this.FlowRows(loop.Expression).Rows;
            return new NativePlpgsqlForRows(name,rows,this.WithFlowRow(local,name,rows,()=>this.FlowLoopBody(loop.Statement)));
        }
        private NativePlpgsqlTry FlowTry(TryStatementSyntax guarded,string? savepoint){
            var flow=this.flow!;
            var (before,written)=(flow.Stops,flow.Writes);
            flow.Writes=false;
            // 外側の区間の中では、外側が止まらない決まりのままにしている。
            if(savepoint is null?!before&&flow.Savings==0:!flow.Begins||!before&&flow.Savings==0){throw Unknown(guarded);}
            if(savepoint is not null){
                flow.Stops=false;
                flow.Savings++;
            }
            var body=this.FlowBody(guarded.Block);
            if(savepoint is not null){flow.Savings--;}
            // 取り消す所の無い区間に、書き込みは置けない。
            else if(flow.Writes){throw Unknown(guarded);}
            var stops=flow.Stops;
            var handlers=ImmutableArray.CreateBuilder<NativePlpgsqlHandler>();
            var restores=false;
            foreach(var handler in guarded.Catches){
                var statements=handler.Block.Statements;
                // 受けないエラーのときに、止まる決まりを戻すためだけの処理。
                if(handler is{Filter:null,Declaration:null}&&statements is [ExpressionStatementSyntax{Expression:AssignmentExpressionSyntax setting},ThrowStatementSyntax{Expression:null}]&&this.IsFlowMember(setting.Left,"StopOnError")&&this.ConstantOf(setting.Right) is true){
                    restores=true;
                    continue;
                }
                var filter=this.Plain(handler.Filter?.FilterExpression??throw Unknown(handler));
                if(flow.Window is not null){
                    if(filter is not BinaryExpressionSyntax{RawKind:(int)SyntaxKind.LogicalAndExpression} both||this.FlowWindow(both.Left)?.Name!="CanCatch"){throw Unknown(handler);}
                    filter=both.Right;
                }
                if(this.FlowFunction(filter) is not("Catches",var arguments)){throw Unknown(handler);}
                var first=0;
                if(savepoint is not null){
                    // 区間の書き込みを取り消す文。PostgreSQL では、受けた時に取り消されている。
                    if(statements.Count==0||this.FlowWindow(statements[0]) is not("RollbackTransaction",[var point])||this.TextOf(point.Expression)!=savepoint){throw Unknown(handler);}
                    first=1;
                }
                flow.Stops=savepoint is null&&before;
                handlers.Add(new([..arguments.Skip(1).Select(number=>Condition(number.Expression)).Distinct()],this.FlowRange(statements,first,statements.Count)));
                stops&=flow.Stops;
            }
            if(savepoint is not null&&flow.Savings==0&&!restores){throw Unknown(guarded);}
            flow.Stops=stops;
            flow.Writes|=written||savepoint is not null;
            return new(body,handlers.ToImmutable());

            string Condition(ExpressionSyntax number)=>this.ConstantOf(number) switch{
                8134=>"division_by_zero",
                2601 or 2627=>"unique_violation",
                515=>"not_null_violation",
                8115 or 220=>"numeric_value_out_of_range",
                8152=>"string_data_right_truncation",
                SqlRaised=>"raise_exception",
                PlpgsqlFunctions.NoData=>"no_data_found",
                PlpgsqlFunctions.TooMany=>"too_many_rows",
                PlpgsqlFunctions.NoBranch=>"case_not_found",
                _=>throw Unknown(number)
            };
        }
        // 変数=sql.Output<型>(何番目か); の形。
        private (string Target,int Position)? FlowOutput(StatementSyntax statement)=>statement is ExpressionStatementSyntax{Expression:AssignmentExpressionSyntax{RawKind:(int)SyntaxKind.SimpleAssignmentExpression} assignment}
            &&this.FlowWindow(assignment.Right) is("Output",[var position])?(this.FlowTarget(assignment.Left),this.NumberOf(position.Expression)):null;
        private NativeProcedureCall FlowExecute(ExpressionSyntax at,SeparatedSyntaxList<ArgumentSyntax> arguments,Dictionary<int,string> received){
            var passed=arguments.Skip(2).Select((argument,index)=>{
                if(argument.Expression is not TupleExpressionSyntax{Arguments:[var name,var given]}||!this.IsNullLiteral(name.Expression)){throw Unknown(argument);}
                var value=this.FlowValue(given.Expression);
                var output=received.Remove(index,out var target);
                return output&&(value is not NativeParameterExpression variable||variable.Name!=target)?throw Unknown(argument):new NativeProcedureArgument(null,value,output);
            }).ToImmutableArray();
            if(received.Count!=0){throw Unknown(at);}
            this.FlowGuard(at);
            this.flow!.Writes=true;
            return new(this.TextOf(arguments[0].Expression),this.TextOf(arguments[1].Expression),passed,null);
        }
    }
}
