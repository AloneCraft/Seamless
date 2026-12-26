using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlTranslation;
using ScriptDom=Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Seamless.Database.SqlServer;

public static partial class SqlServerRoutineCompiler{
    // 型を付けた整数・真偽か null だけの値。代入先の型で決まるので、型の指定は要らない。
    [GeneratedRegex("\\A\\((?:[A-Za-z_.:0-9]+\\?\\)(?<value>null)|(?:byte|short|int|long)\\?\\)(?<value>-?[0-9]+)|bool\\?\\)(?<value>true|false))\\z",RegexOptions.CultureInvariant)]
    private static partial Regex Constant{get;}
    // 途中の RETURN か、くり返しがある本体。文の並びのまま C# にする。
    private static bool HasFlow(IEnumerable<ScriptDom.TSqlStatement> statements)=>statements.SkipLast(1).Any(static statement=>{
        var visitor=new FlowVisitor();
        statement.Accept(visitor);
        return visitor.Found;
    });
    private sealed class FlowVisitor:ScriptDom.TSqlFragmentVisitor{
        internal bool Found{get;private set;}
        public override void Visit(ScriptDom.ReturnStatement node)=>this.Found=true;
        public override void Visit(ScriptDom.WhileStatement node)=>this.Found=true;
    }

    /// <summary>変数・条件・くり返し・途中の RETURN でできた関数の本体を、同じ並びの C# の文にする。表を読む文は受け付けない。</summary>
    private sealed class FlowWriter(RoutineCatalog routine,SqlBinder binder,CSharpEmitter emitter,Dictionary<string,BoundExpression> variables,HashSet<string> identifiers,Func<ScriptDom.ScalarExpression,string> returned){
        private const int maximumDepth=64;
        private readonly BoundScope scope=new(null);
        private readonly Dictionary<string,(string Name,SqlTypeDescriptor Type)> locals=new(StringComparer.Ordinal);
        private readonly StringBuilder hoisted=new();
        private readonly StringBuilder code=new();

        internal string Write(IEnumerable<ScriptDom.TSqlStatement> statements,IReadOnlyDictionary<string,string> parameterNames,string? collation){
            foreach(var parameter in routine.Parameters){
                // 値を入れ直せるのは、C# の型が式の中と同じ引数だけ。
                if(parameter.Type is{IsNullable:true,RuntimeType:null}){this.locals.Add(parameter.Name,(parameterNames[parameter.Name],ExpressionType(parameter.Type,collation)));}
            }
            this.Block(statements,0);
            return this.hoisted.Append(this.code).ToString();
        }

        // 必ず RETURN・BREAK・CONTINUE で終わる並びなら true。その後ろの文は実行されない。
        private bool Block(IEnumerable<ScriptDom.TSqlStatement> statements,int depth){
            if(depth>maximumDepth){throw new Unsupported("文の入れ子が深すぎます。");}
            foreach(var statement in statements){
                if(this.Statement(statement,depth)){return true;}
            }
            return false;
        }
        private bool Child(ScriptDom.TSqlStatement statement,int depth){
            this.code.Append('{');
            var ends=this.Block([statement],depth+1);
            this.code.Append('}');
            return ends;
        }
        private bool Statement(ScriptDom.TSqlStatement statement,int depth){
            switch(statement){
                case ScriptDom.BeginEndBlockStatement block and not ScriptDom.BeginEndAtomicBlockStatement:
                    return this.Block(block.StatementList.Statements,depth+1);
                case ScriptDom.DeclareVariableStatement declaration:
                    foreach(var variable in declaration.Declarations){this.Declare(variable,depth);}
                    return false;
                case ScriptDom.SetVariableStatement{Expression:{} value,FunctionCallExists:false,CursorDefinition:null,Identifier:null} set:
                    this.Assign(set.Variable,set.AssignmentKind,value,set);
                    return false;
                case ScriptDom.SelectStatement{Into:null,On:null,WithCtesAndXmlNamespaces:null,ComputeClauses.Count:0,OptimizerHints.Count:0,
                    QueryExpression:ScriptDom.QuerySpecification{UniqueRowFilter:ScriptDom.UniqueRowFilter.NotSpecified,TopRowFilter:null,FromClause:null,WhereClause:null,
                        GroupByClause:null,HavingClause:null,WindowClause:null,OrderByClause:null,OffsetClause:null} select}
                    when select.SelectElements.All(static item=>item is ScriptDom.SelectSetVariable):
                    foreach(var item in select.SelectElements.Cast<ScriptDom.SelectSetVariable>()){this.Assign(item.Variable,item.AssignmentKind,item.Expression,item);}
                    return false;
                case ScriptDom.IfStatement branch:{
                    this.code.Append("if(").Append(this.Condition(branch.Predicate)).Append(')');
                    var ends=this.Child(branch.ThenStatement,depth);
                    if(branch.ElseStatement is not{} otherwise){return false;}
                    this.code.Append("else");
                    return this.Child(otherwise,depth)&&ends;
                }
                case ScriptDom.WhileStatement loop:
                    this.code.Append("while(").Append(this.Condition(loop.Predicate)).Append(')');
                    this.Child(loop.Statement,depth);
                    return false;
                case ScriptDom.BreakStatement:
                    this.code.Append("break;");
                    return true;
                case ScriptDom.ContinueStatement:
                    this.code.Append("continue;");
                    return true;
                case ScriptDom.ReturnStatement{Expression:{} value}:
                    this.code.Append(returned(value));
                    return true;
                case ScriptDom.SelectStatement:
                    throw new Unsupported("くり返しか途中の RETURN がある関数の中で、表を読む SELECT は C# 変換に未対応です。");
                default:
                    throw new Unsupported($"関数本体の {statement.GetType().Name} は C# 変換に未対応です。");
            }
        }
        private void Declare(ScriptDom.DeclareVariableElement variable,int depth){
            var sqlName=variable.VariableName.Value;
            if(variables.ContainsKey(sqlName)){throw new Unsupported($"ローカル変数 {sqlName} の名前は未対応です。");}
            var type=binder.LocalVariableType(variable.DataType);
            var name=CSharpNames.Identifier(sqlName.TrimStart('@'));
            var candidate=name;
            for(var number=2;!identifiers.Add(candidate.TrimStart('@'));number++){candidate=name.TrimStart('@')+number.ToString(CultureInfo.InvariantCulture);}
            var empty=ProcedureTranslator.Constrain("null",type)??"null";
            // 値を入れる宣言は、型の長さと桁が呼び出しに残らないときだけ、宣言と代入を1つにする。
            var direct=depth==0&&variable.Value is not null&&empty=="null";
            var target=depth==0?this.code:this.hoisted;
            target.Append(CSharpEmitter.OutputType(type)).Append(' ').Append(candidate).Append('=').Append(direct?this.Value(variable.Value!,type):empty).Append(';');
            // 宣言は1度だけ効き、後ろの全部の文から見える。
            this.locals.Add(sqlName,(candidate,type));
            variables.Add(sqlName,new BoundLiteral(ProcedureTranslator.Read(candidate,type),type));
            if(variable.Value is{} initial&&!direct){this.code.Append(candidate).Append('=').Append(this.Value(initial,type)).Append(';');}
        }
        private void Assign(ScriptDom.VariableReference variable,ScriptDom.AssignmentKind kind,ScriptDom.ScalarExpression value,ScriptDom.TSqlFragment at){
            if(!this.locals.TryGetValue(variable.Name,out var target)){throw new Unsupported($"変数 {variable.Name} への代入は C# 変換に未対応です。");}
            var assigned=ProcedureTranslator.Compound(new ScriptDom.VariableReference{Name=variable.Name},kind,value,at);
            this.code.Append(target.Name).Append('=').Append(this.Value(assigned,target.Type)).Append(';');
        }
        private string Value(ScriptDom.ScalarExpression value,SqlTypeDescriptor target)=>
            Constant.Replace(ProcedureTranslator.Assigned(binder,emitter,binder.BindScalar(value,this.scope,aggregateAllowed:false),target,value),"${value}");
        private string Condition(ScriptDom.BooleanExpression predicate)=>emitter.ConditionResult(binder.BindBoolean(predicate,this.scope,aggregateAllowed:false));
    }
}
