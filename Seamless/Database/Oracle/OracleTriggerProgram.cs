using System.Collections.Immutable;
using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlTranslation;
using static Seamless.Database.SqlServer.SqlServerTriggerProgram;

namespace Seamless.Database.Oracle;

/// <summary>
/// トリガーの文を、手続きと同じ文の並びにする。比べ方や空の文字列の決まりは、手続きの書き手がそのまま受け持つ。
/// 同じ動きにできない形は、理由を付けて断る。
/// </summary>
/// <param name="watched">トリガーのある表。</param>
/// <param name="inserted">入った行の表。</param>
/// <param name="deleted">消えた行の表。</param>
internal sealed class OracleTriggerProgram(NativeTypeSource source,NativeTable watched,NativeTable inserted,NativeTable deleted){
    /// <summary>トリガーを動かした文の、行の数を表す変数。@ で始まらないので、元の変数と重ならない。</summary>
    internal const string Rows="#rows";
    // 1つの問い合わせが読む表。Prefix は、結合した後の列の名前の前に付く文字。
    private sealed record Leaf(NativeTable Table,string? Schema,string Name,string Prefix);
    private sealed record Scope(Scope? Parent,Leaf[] Leaves);
    private static readonly Scope empty=new(null,[]);
    /// <summary>UPDATE(列) で調べる列。順番の数が、変数の名前になる。</summary>
    internal List<string> Updated{get;}=[];
    /// <summary>入った行と消えた行のうち、文が読む列。</summary>
    internal HashSet<string> InsertedColumns{get;}=new(StringComparer.Ordinal);
    internal HashSet<string> DeletedColumns{get;}=new(StringComparer.Ordinal);
    internal bool ReadsInserted{get;private set;}
    internal bool ReadsDeleted{get;private set;}
    internal static string UpdatedName(int index)=>"#updated"+(index+1).ToString(CultureInfo.InvariantCulture);
    // @@ROWCOUNT が、まだトリガーを動かした文の行の数か。
    private bool counted=true;
    // 取り込みは、datetime の列を C# の DateTime にする。読み戻すと datetime2(7) になるので、変数と今の時刻も、列と同じ桁にする。
    private readonly bool widened=!(source.Catalog?.Schemas??[]).SelectMany(static schema=>schema.Tables).SelectMany(static table=>table.Columns).Any(static column=>column.Type.SqlTypeName=="datetime");
    // 取り消した後に、終わらずに次の文へ進むか。SQL Server は、続きの文を取引の外で動かす。
    private bool continues;

    private static NotSupportedException Unsupported(string text)=>new("トリガーのこの形は、Oracle の形で書けません。"+text);

    // ---- 文 ----
    internal ImmutableArray<NativeScalarStatement> Read(SqlServerTriggerProgram program)=>this.Block(program.Body,0,top:true);
    private ImmutableArray<NativeScalarStatement> Block(Statement[] statements,int start,bool top){
        var result=ImmutableArray.CreateBuilder<NativeScalarStatement>();
        for(var index=start;index<statements.Length;index++){
            var statement=statements[index];
            if(this.continues&&statement.Kind is not(StatementKind.Return or StatementKind.SetNoCount or StatementKind.Declare)){throw Unsupported("取り消した後に、RETURN で終わらずに続きの文を動かしています。");}
            switch(statement){
                case{Kind:StatementKind.Return} when top:return result.ToImmutable();
                // 「条件が合えば終わる」は、残りの文を「合わないとき」に入れる。
                case{Kind:StatementKind.If,Predicate:{} leaving,Then:{} then,Else:null} when top&&Leaves(then):{
                    var condition=this.Of(leaving,empty);
                    this.counted=false;
                    var rest=this.Block(statements,index+1,top:true);
                    if(!rest.IsEmpty){result.Add(new NativeScalarIf(condition,[],rest));}
                    return result.ToImmutable();
                }
                // 中のエラーは、そのまま外へ出す。取り消しも記録も、外の文と一緒に消える。
                case{Kind:StatementKind.TryCatch,Steps:{} body,Else.Steps:{} handler}:
                    if(!OnlyReports(handler)){throw Unsupported("エラーを受け止めて続ける TRY … CATCH があります。");}
                    result.AddRange(this.Block(body,0,top&&index==statements.Length-1));
                    break;
                case{Kind:StatementKind.Block,Steps:{} steps}:
                    result.AddRange(this.Block(steps,0,top&&index==statements.Length-1));
                    break;
                case{Kind:StatementKind.RaiseError}:
                    if(index+1>=statements.Length||!RollsBack(statements[index+1])||statements.Skip(index+2).Any(static rest=>rest.Kind!=StatementKind.Return)){
                        throw Unsupported("RAISERROR のすぐ後で取り消して終わる形だけを書けます。");
                    }
                    this.continues|=statements.Length==index+2;
                    result.Add(this.Raise(statement));
                    return result.ToImmutable();
                default:
                    this.Statement(statement,result);
                    if(statement.Kind!=StatementKind.Declare){this.counted=false;}
                    break;
            }
        }
        return result.ToImmutable();
    }
    private static bool Leaves(Statement statement)=>statement is{Kind:StatementKind.Return} or{Kind:StatementKind.Block,Steps:[{Kind:StatementKind.Return}]};
    private static bool RollsBack(Statement statement)=>statement switch{
        {Kind:StatementKind.Rollback}=>true,
        {Kind:StatementKind.Block,Steps:[var only]}=>RollsBack(only),
        {Kind:StatementKind.If,Else:null,Predicate:{Kind:ExpressionKind.Compare,Comparison:BooleanComparisonType.GreaterThan,Operands:[{Kind:ExpressionKind.TransactionCount},{Kind:ExpressionKind.Integer,Integer:0}]},Then:{} then}=>RollsBack(then),
        _=>false
    };
    // 知らせと記録の手続きを呼び、取り消すだけの CATCH か。
    private static bool OnlyReports(Statement[] handler)=>handler.Any(RollsBack)&&handler.All(static statement=>RollsBack(statement)||statement.Kind is StatementKind.Execute or StatementKind.SetNoCount);
    private void Statement(Statement statement,ImmutableArray<NativeScalarStatement>.Builder result){
        switch(statement){
            case{Kind:StatementKind.SetNoCount}:return;
            case{Kind:StatementKind.Declare,Variables:{} variables}:
                result.AddRange(variables.Select(variable=>new NativeProcedureDeclare(variable.Name,variable switch{
                    {Special:null,Type:SqlDataTypeOption.TinyInt}=>"tinyint",{Special:null,Type:SqlDataTypeOption.SmallInt}=>"smallint",{Special:null,Type:SqlDataTypeOption.Int}=>"int",
                    {Special:null,Type:SqlDataTypeOption.BigInt}=>"bigint",{Special:null,Type:SqlDataTypeOption.Bit}=>"bit",{Special:null,Type:SqlDataTypeOption.DateTime}=>this.widened?"datetime2(7)":"datetime",
                    _=>throw Unsupported("変数 "+variable.Name+" の型を書けません。")
                })));
                return;
            case{Kind:StatementKind.SetVariable,Assignments:[var assignment]}:result.Add(new NativeScalarSet(assignment.Name,this.Of(assignment.Value,empty)));return;
            case{Kind:StatementKind.If,Predicate:{} predicate,Then:{} then}:{
                var condition=this.Of(predicate,empty);
                var enclosing=this.continues;
                var first=this.Branch(then);
                var after=this.continues;
                this.continues=enclosing;
                result.Add(new NativeScalarIf(condition,first,statement.Else is{} other?this.Branch(other):[]));
                this.continues|=after;
                return;
            }
            case{Kind:StatementKind.SelectIntoVariables,Assignments:{} assignments,Relations:{} relations}:{
                var targets=assignments.Select(static item=>item.Name).ToImmutableArray();
                var leaves=this.Joined(relations);
                var scope=new Scope(empty,leaves);
                var query=this.Query(leaves,scope,statement.Predicate is{} filter?[filter]:[]);
                if(assignments is [{Value:{Kind:ExpressionKind.CountAll or ExpressionKind.Sum} total}]){
                    result.Add(new NativeProcedureAssignment(new(query with{Stages=query.Stages.Add(this.Total(total,scope))},[new NativeColumnExpression("Value")]),targets));
                }else{result.Add(new NativeProcedureAssignment(new(query,[..assignments.Select(item=>this.Of(item.Value,scope))]),targets));}
                return;
            }
            case{Kind:StatementKind.InsertValues,Relations:[var target],Columns:{} columns,Arguments:{} values}:{
                var table=this.Target(target);
                result.Add(new NativeProcedureInsertRows(table.Schema,table.Name,[..columns.Select(name=>Column(table,name))],[new([..values.Select(value=>this.Of(value,empty))])],null));
                return;
            }
            case{Kind:StatementKind.InsertFromInserted,Relations:[var target],Columns:{} columns,Arguments:{} values}:{
                var table=this.Target(target);
                var conditions=new List<Expression>();
                var relations=new List<Relation>();
                if(statement.From is{} from){Flatten(from,relations,conditions);}else{relations.Add(new("inserted",null,null));}
                if(statement.Predicate is{} filter){conditions.Add(filter);}
                var leaves=this.Joined(relations);
                var scope=new Scope(empty,leaves);
                result.Add(new NativeProcedureInsertRows(table.Schema,table.Name,[..columns.Select(name=>Column(table,name))],[],
                    new(this.Query(leaves,scope,conditions),[..values.Select(value=>this.Of(value,scope))])));
                return;
            }
            case{Kind:StatementKind.Update,Relations:[var target],Assignments:{} assignments,Predicate:{} predicate}:result.Add(this.Update(target,assignments,predicate,statement.From));return;
            default:throw Unsupported("文 "+statement.Kind+" を書けません。");
        }
    }
    private ImmutableArray<NativeScalarStatement> Branch(Statement statement){
        this.counted=false;
        return this.Block([statement],0,top:false);
    }
    private NativeProcedureThrow Raise(Statement statement){
        if(statement.Arguments is not [{Kind:ExpressionKind.Text,Name:{} format},{Kind:ExpressionKind.Integer,Integer:>=0 and<=18},{Kind:ExpressionKind.Integer,Integer:var state and>=1 and<=127},..var arguments]){
            throw Unsupported("RAISERROR の、文の定数、重大度 18 まで、状態 1 から 127 までの形だけを書けます。");
        }
        var parts=format.Split("%d",StringSplitOptions.None);
        if(parts.Length!=arguments.Length+1||parts.Any(static part=>part.Contains('%'))||arguments.Any(static argument=>argument.Kind!=ExpressionKind.Variable)){throw Unsupported("RAISERROR の文に入れられるのは、整数の変数の %d だけです。");}
        NativeExpression message=new NativeConstantExpression(parts[0]);
        for(var index=0;index<arguments.Length;index++){
            message=new NativeSqlOperator("Concat",[message,new NativeSqlOperator("IsNullValue",[new NativeSqlConversion("nvarchar(20)",this.Of(arguments[index],empty)),new NativeConstantExpression("(null)")])]);
            if(parts[index+1].Length>0){message=new NativeSqlOperator("Concat",[message,new NativeConstantExpression(parts[index+1])]);}
        }
        return new(new NativeConstantExpression(50000),message,new NativeConstantExpression(state));
    }

    // ---- 更新 ----
    private NativeProcedureUpdate Update(Relation target,Assignment[] assignments,Expression predicate,FromItem? from){
        var conditions=new List<Expression>();
        var relations=new List<Relation>();
        if(from is not null){Flatten(from,relations,conditions);}
        conditions.Add(predicate);
        // FROM に、書き換える表そのものが入っていれば、その行を書き換える。
        var own=relations.FindIndex(relation=>relation.Alias is{} alias&&target.Schema is null&&Same(alias,target.Name));
        if(own<0){own=relations.FindIndex(relation=>relation.Alias is null&&Same(relation.Name,target.Name)&&(relation.Schema is null||target.Schema is null||Same(relation.Schema,target.Schema)));}
        var instance=own<0?target:relations[own];
        if(own>=0){relations.RemoveAt(own);}
        var table=this.Target(instance);
        if(relations.Any(relation=>this.Find(relation) is{} other&&other.Schema==table.Schema&&other.Name==table.Name)){throw Unsupported("書き換える表を、別の名前でもう一度読む UPDATE です。");}
        var row=new Scope(empty,[new(table,instance.Schema??(instance.Alias is null?table.Schema:null),instance.Alias??instance.Name,"")]);
        if(assignments.Any(static item=>item.XmlModify)){throw Unsupported("xml の中身を書き換えています。");}
        ImmutableArray<string> columns=[..assignments.Select(item=>Column(table,item.Name))];
        if(relations.Count==0){return new(table.Schema,table.Name,columns,[..assignments.Select(item=>this.Of(item.Value,row))],this.All(conditions,row));}
        var values=assignments.Select(item=>{
            var leaves=this.Joined(relations);
            var scope=new Scope(row,leaves);
            if(!this.Reads(item.Value,scope)){return this.Of(item.Value,row);}
            // 当たる行が2つ以上あると、SQL Server はどれか1つの値を使う。どれかは決まっていない。
            if(!this.IsSingle(leaves,conditions,scope)){throw Unsupported("UPDATE … FROM で、1つの行に2つ以上の行が当たりえます。");}
            var query=this.Query(leaves,scope,conditions);
            return new NativeScalarQuery(query with{Stages=query.Stages.Add(new NativeSelect([new("Value",this.Of(item.Value,scope))]))});
        }).ToImmutableArray();
        return new(table.Schema,table.Name,columns,values,this.Exists(relations,conditions,row));
    }
    private NativeSqlOperator Exists(IReadOnlyList<Relation> relations,IReadOnlyList<Expression> conditions,Scope parent){
        var leaves=this.Joined(relations);
        var scope=new Scope(parent,leaves);
        var query=this.Query(leaves,scope,conditions);
        return new("Exists",[new NativeScalarQuery(query with{Stages=query.Stages.Add(new NativeSelect([new("Value",new NativeConstantExpression(1))]))})]);
    }
    // どの表も、主キーの全部の列が、もう決まった値と等しいか。
    private bool IsSingle(Leaf[] leaves,IEnumerable<Expression> conditions,Scope scope){
        var parts=conditions.SelectMany(Parts).Where(static part=>part is{Kind:ExpressionKind.Compare,Comparison:BooleanComparisonType.Equals,Operands.Length:2}).ToArray();
        var known=new HashSet<Leaf>();
        while(leaves.FirstOrDefault(leaf=>!known.Contains(leaf)&&leaf.Table.PrimaryKey.Length>0&&leaf.Table.PrimaryKey.All(key=>parts.Any(part=>Decides(part.Operands![0],part.Operands[1],leaf,key)||Decides(part.Operands[1],part.Operands[0],leaf,key)))) is{} next){known.Add(next);}
        return known.Count==leaves.Length;

        bool Decides(Expression left,Expression right,Leaf leaf,string key)=>left.Kind==ExpressionKind.Column&&this.Resolve(left,scope) is{Depth:0} found&&found.Leaf==leaf&&found.Column==key
            &&right.Kind is ExpressionKind.Column or ExpressionKind.Integer or ExpressionKind.Variable&&(right.Kind!=ExpressionKind.Column||this.Resolve(right,scope) is var other&&(other.Depth>0||known.Contains(other.Leaf)));
    }
    private static IEnumerable<Expression> Parts(Expression expression)=>expression is{Kind:ExpressionKind.And,Operands:[var left,var right]}?Parts(left).Concat(Parts(right)):[expression];
    // 式が、いちばん内側の表を読むか。中の問い合わせがあれば、読むと見なす。
    private bool Reads(Expression expression,Scope scope)=>expression.Kind switch{
        ExpressionKind.Column=>this.Resolve(expression,scope).Depth==0,
        ExpressionKind.SelectValue or ExpressionKind.InSubquery=>this.Correlated(expression,scope),
        _=>(expression.Operands??[]).Any(operand=>this.Reads(operand,scope))
    };
    private bool Correlated(Expression expression,Scope scope){
        if(expression is not{Kind:ExpressionKind.SelectValue,Source:{} read}){return (expression.Operands??[]).Any(operand=>operand.Kind==ExpressionKind.SelectValue?this.Correlated(operand,scope):this.Reads(operand,scope));}
        var inner=new Scope(scope,this.Joined([read]));
        return (expression.Operands??[]).SelectMany(Columns).Any(column=>this.Resolve(column,inner).Depth==1);

        static IEnumerable<Expression> Columns(Expression part)=>part.Kind==ExpressionKind.Column?[part]:part.Kind==ExpressionKind.SelectValue?throw Unsupported("問い合わせの中の問い合わせが深すぎます。"):(part.Operands??[]).SelectMany(Columns);
    }

    // ---- 表 ----
    private static bool Same(string left,string right)=>left.Equals(right,StringComparison.OrdinalIgnoreCase);
    private static void Flatten(FromItem from,List<Relation> relations,List<Expression> conditions){
        if(from.Table is{} table){
            relations.Add(table);
            return;
        }
        Flatten(from.Left??throw Unsupported("FROM を読めません。"),relations,conditions);
        Flatten(from.Right??throw Unsupported("FROM を読めません。"),relations,conditions);
        if(from.On is{} condition){conditions.Add(condition);}
    }
    private NativeTable? Find(Relation relation){
        if(relation.Schema is null&&Same(relation.Name,"inserted")){
            this.ReadsInserted=true;
            return inserted;
        }
        if(relation.Schema is null&&Same(relation.Name,"deleted")){
            this.ReadsDeleted=true;
            return deleted;
        }
        var schemas=relation.Schema is{} known?[known]:new[]{watched.Schema,"dbo"};
        return schemas.Select(owner=>(source.Catalog?.Schemas??[]).Where(item=>Same(item.Name,owner)).SelectMany(item=>item.Tables.Where(table=>Same(table.Name,relation.Name)).Select(table=>source.Table(item.Name,table.Name))).FirstOrDefault()).OfType<NativeTable>().FirstOrDefault();
    }
    private NativeTable Table(Relation relation)=>this.Find(relation)??throw new NotSupportedException("トリガーが使う表がありません。 "+(relation.Schema is null?"":relation.Schema+".")+relation.Name);
    private NativeTable Target(Relation relation){
        var table=this.Table(relation);
        return ReferenceEquals(table,inserted)||ReferenceEquals(table,deleted)?throw Unsupported("入った行と消えた行は、書き換えられません。"):table;
    }
    private Leaf[] Joined(IReadOnlyList<Relation> relations)=>[..relations.Select((relation,index)=>{
        var table=this.Table(relation);
        var outside=string.Concat(Enumerable.Repeat("Item1.",relations.Count-1-index));
        return new Leaf(table,relation.Alias is null?relation.Schema??(ReferenceEquals(table,inserted)||ReferenceEquals(table,deleted)?null:table.Schema):null,relation.Alias??relation.Name,index==0?outside:outside+"Item2.");
    })];
    private NativeQuery Query(Leaf[] leaves,Scope scope,IReadOnlyList<Expression> conditions){
        var stages=leaves.Skip(1).Select(static leaf=>(NativeQueryStage)new NativeJoin(new(leaf.Table,[]),[],false)).ToImmutableArray();
        return new(leaves[0].Table,this.All(conditions,scope) is{} filter?stages.Add(new NativeFilter(filter)):stages);
    }
    private NativeExpression? All(IReadOnlyList<Expression> conditions,Scope scope)=>conditions.Count==0?null:conditions.Select(condition=>this.Of(condition,scope)).Aggregate(static (left,right)=>new NativeBinaryExpression("&&",left,right));
    private static string Column(NativeTable table,string name)=>table.Columns.FirstOrDefault(column=>Same(column.Name,name))?.Name??throw new NotSupportedException("トリガーが使う列がありません。 "+table.Name+"."+name);
    // 内側の表から順に探す。名前だけで2つに当たる列は、SQL Server でもエラーになる。
    private (Leaf Leaf,string Column,int Depth) Resolve(Expression column,Scope scope){
        var depth=0;
        for(var current=scope;current is not null;current=current.Parent,depth++){
            var found=current.Leaves.Where(leaf=>column.Qualifier is not{} qualifier||Same(leaf.Name,qualifier)&&(column.Schema is null||leaf.Schema is{} owner&&Same(owner,column.Schema)))
                .Where(leaf=>column.Qualifier is not null||leaf.Table.Columns.Any(item=>Same(item.Name,column.Name!))).ToArray();
            if(found.Length>1){throw Unsupported("列 "+column.Name+" が、どの表の列か決まりません。");}
            if(found.Length==0){continue;}
            var name=Column(found[0].Table,column.Name!);
            if(ReferenceEquals(found[0].Table,inserted)){this.InsertedColumns.Add(name);}
            if(ReferenceEquals(found[0].Table,deleted)){this.DeletedColumns.Add(name);}
            return (found[0],name,depth);
        }
        throw new NotSupportedException("トリガーが使う列がありません。 "+(column.Qualifier is null?"":column.Qualifier+".")+column.Name);
    }

    // ---- 式 ----
    private NativeExpression Of(Expression expression,Scope scope){
        switch(expression){
            case{Kind:ExpressionKind.Integer}:return new NativeConstantExpression(expression.Integer);
            case{Kind:ExpressionKind.Text,Name:{} text}:
                return expression.Unicode?new NativeConstantExpression(text):new NativeSqlConversion(FormattableString.Invariant($"varchar({Math.Max(text.Length,1)})"),new NativeConstantExpression(text));
            case{Kind:ExpressionKind.Variable,Name:{} name}:return new NativeParameterExpression(name);
            case{Kind:ExpressionKind.Column}:{
                var (leaf,column,depth)=this.Resolve(expression,scope);
                return new NativeColumnExpression(leaf.Prefix+column){OuterDepth=depth};
            }
            case{Kind:ExpressionKind.Compare,Operands:[var left,var right]}:return Compared(expression.Comparison switch{
                BooleanComparisonType.Equals=>"==",BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation=>"!=",
                BooleanComparisonType.LessThan=>"<",BooleanComparisonType.LessThanOrEqualTo=>"<=",BooleanComparisonType.GreaterThan=>">",BooleanComparisonType.GreaterThanOrEqualTo=>">=",
                _=>throw Unsupported("比べ方 "+expression.Comparison+" を書けません。")
            },left,right);
            case{Kind:ExpressionKind.And or ExpressionKind.Or,Operands:[var left,var right]}:return new NativeBinaryExpression(expression.Kind==ExpressionKind.And?"&&":"||",this.Of(left,scope),this.Of(right,scope));
            case{Kind:ExpressionKind.Not,Operands:[var value]}:
                // 中に NULL があると、「無い」と「不明」で答えが変わる。
                if(HasSearch(value)){throw Unsupported("NOT の中に IN (SELECT …) があります。");}
                return new NativeUnaryExpression("!",this.Of(value,scope));
            case{Kind:ExpressionKind.Between,Operands:[var value,var low,var high]}:return new NativeBinaryExpression("&&",Compared(">=",value,low),Compared("<=",value,high));
            case{Kind:ExpressionKind.NotBetween,Operands:[var value,var low,var high]}:return new NativeBinaryExpression("||",Compared("<",value,low),Compared(">",value,high));
            case{Kind:ExpressionKind.IsNull,Operands:[var value]}:return new NativeSqlOperator("IsNull",[this.Of(value,scope)]);
            case{Kind:ExpressionKind.IsNotNull,Operands:[var value]}:return new NativeUnaryExpression("!",new NativeSqlOperator("IsNull",[this.Of(value,scope)]));
            case{Kind:ExpressionKind.Add,Operands:[var left,var right]}:return new NativeSqlOperator(this.IsText(left,scope)&&this.IsText(right,scope)?"Concat":"Add",[this.Of(left,scope),this.Of(right,scope)]);
            case{Kind:ExpressionKind.GetDate}:{
                var now=new NativeSqlOperator("Function",[new NativeConstantExpression("GETDATE")]);
                return this.widened?new NativeSqlConversion("datetime2(7)",now):now;
            }
            case{Kind:ExpressionKind.RowCount}:return this.counted?new NativeParameterExpression(Rows):throw Unsupported("@@ROWCOUNT は、最初の文で変数に入れてください。");
            case{Kind:ExpressionKind.ColumnUpdated,Name:{} name}:{
                var column=Column(watched,name);
                if(!this.Updated.Contains(column)){this.Updated.Add(column);}
                return new NativeBinaryExpression("==",new NativeParameterExpression(UpdatedName(this.Updated.IndexOf(column))),new NativeConstantExpression(1)){UsesSqlNullSemantics=true};
            }
            case{Kind:ExpressionKind.ScalarFunction,Schema:{} owner,Name:{} name}:return new NativeScalarCall(owner,name,[]);
            case{Kind:ExpressionKind.InSubquery,Operands:[var value,{Kind:ExpressionKind.SelectValue,Source:{} read,Operands:[var inside,..var filters]}]}:{
                if(inside.Kind is ExpressionKind.CountAll or ExpressionKind.Sum){throw Unsupported("集計した値を IN で探しています。");}
                var leaves=this.Joined([read]);
                var inner=new Scope(scope,leaves);
                var query=this.Query(leaves,inner,filters);
                // 探す値は、外の行の値。内側の表に同じ名前の列があっても、読まない。
                var match=new NativeBinaryExpression("==",this.Of(value,new(scope,[])),this.Of(inside,inner)){UsesSqlNullSemantics=true};
                return new NativeSqlOperator("Exists",[new NativeScalarQuery(query with{Stages=[..query.Stages,new NativeFilter(match),new NativeSelect([new("Value",new NativeConstantExpression(1))])]})]);
            }
            case{Kind:ExpressionKind.SelectValue,Source:{} read,Operands:[var value,..var filters]}:{
                var leaves=this.Joined([read]);
                var inner=new Scope(scope,leaves);
                var query=this.Query(leaves,inner,filters);
                if(value.Kind is ExpressionKind.CountAll or ExpressionKind.Sum){return new NativeScalarQuery(query with{Stages=query.Stages.Add(this.Total(value,inner))});}
                query=query with{Stages=query.Stages.Add(new NativeSelect([new("Value",this.Of(value,inner))]))};
                return new NativeScalarQuery(expression.Distinct?query with{Stages=query.Stages.Add(new NativeDistinct())}:query);
            }
            default:throw Unsupported("式 "+expression.Kind+" を書けません。");
        }
        NativeBinaryExpression Compared(string operation,Expression left,Expression right)=>new(operation,this.Of(left,scope),this.Of(right,scope)){UsesSqlNullSemantics=true};
    }
    private NativeAggregate Total(Expression value,Scope scope)=>value is{Kind:ExpressionKind.Sum,Operands:[var operand]}?new("SqlSum",this.Of(operand,scope)):new("Count",null);
    private static bool HasSearch(Expression expression)=>expression.Kind==ExpressionKind.InSubquery||(expression.Operands??[]).Any(HasSearch);
    private bool IsText(Expression expression,Scope scope)=>expression switch{
        {Kind:ExpressionKind.Text}=>true,
        {Kind:ExpressionKind.Column}=>this.Resolve(expression,scope) is var found&&source.Column(found.Leaf.Table.Schema,found.Leaf.Table.Name,found.Column) is{} type&&SqlTypeRules.IsString(type),
        {Kind:ExpressionKind.Add,Operands:[var left,var right]}=>this.IsText(left,scope)&&this.IsText(right,scope),
        _=>false
    };
}
