using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlTranslation;
using static Seamless.Database.SqlServer.SqlServerTriggerProgram;

namespace Seamless.Database.MySql;

/// <summary>トリガーの中の1つの文。</summary>
/// <param name="Target">書き込む表。読むだけなら null。</param>
/// <param name="Columns">書き込む列。</param>
/// <param name="Reads">読む列。行の数や有る無しだけを読む分は、列の名前が空。変わった行は入らない。</param>
/// <param name="Repeats">同じ行を2回以上書くことがあるか。</param>
internal sealed record MySqlTriggerStep((string Schema,string Table)? Target,TriggerActionType Action,ImmutableArray<string> Columns,IReadOnlySet<(string Schema,string Table,string Column)> Reads,bool Repeats);
/// <summary>トリガーを、1つの操作の分だけ書いた物。</summary>
/// <param name="Before">行を書く前に動く分。無ければ null。</param>
/// <param name="After">行を書いた後に動く分。無ければ null。</param>
/// <param name="Assigned">行を書く前に、自分の行で直す列。</param>
/// <param name="Read">行を書いた後に読む、自分の表の列。</param>
/// <param name="Kept">値が変わると同じ結果にならないため、変える文をエラーにする列。</param>
/// <param name="ChecksEveryRow">SQL Server がどれか1行だけを見る所で、全部の行を見るか。</param>
internal sealed record MySqlTriggerText(string? Before,string? After,IReadOnlyList<MySqlTriggerStep> Steps,IReadOnlySet<string> Assigned,IReadOnlySet<string> Read,IReadOnlyList<string> Kept,bool ChecksEveryRow);

// トリガーを書く。SQL Server のトリガーは1つの文につき1回動き、変わった行をまとめて読む。MySQL のトリガーは1行ごとに動き、最後の行かどうかも分からない。
// 1行ずつ動かしても、まとめて動かしたときと同じ結果になると分かる形だけを書く。
internal sealed partial class MySqlWriter{
    /// <summary>消す行があれば必ず取り消すトリガー(INSTEAD OF DELETE)の本体。</summary>
    internal string RejectingTrigger(SqlServerImportedDeleteTriggers.Rejection rejection){
        this.BeginTrigger();
        this.Throw(new NativeConstantExpression(50000),new NativeConstantExpression(rejection.Message),new NativeConstantExpression((int)rejection.State));
        return this.Body([]);
    }
    /// <summary>書き込みの後に動くトリガーを、1つの操作の分だけ書く。</summary>
    internal MySqlTriggerText Trigger(string schema,TableCatalog table,SqlServerTriggerProgram program,TriggerActionType action){
        this.BeginTrigger();
        return new TriggerBody(this,schema,table,action).Write(program);
    }
    private void BeginTrigger(){
        this.BeginWorkTables("");
        this.BeginBody([],[]);
    }

    private sealed class TriggerBody(MySqlWriter writer,string schema,TableCatalog table,TriggerActionType action){
        private const string changed="#changed";
        // 必ず成り立つ条件と、決して成り立たない条件。
        private static readonly Expression always=new(ExpressionKind.Integer,Integer:1),never=new(ExpressionKind.Integer,Integer:0);
        // 変数の値の決まり方。Rows は変わった行の数、Row は変わった行のどれか1つの値。
        private enum Value{Plain,Rows,Row}
        private enum Origin{Table,Inserted,Deleted,Own}
        // 問い合わせの中で読める行。Own は自分の表の全部の行で、途中まで書き換わっている。
        private sealed class Row(string schema,TableCatalog table,string alias,string qualifier,string? qualifierSchema,Origin origin){
            internal string Schema=>schema;
            internal TableCatalog Table=>table;
            internal string Alias{get;set;}=alias;
            internal string Qualifier=>qualifier;
            internal string? QualifierSchema=>qualifierSchema;
            internal Origin Origin{get;set;}=origin;
            internal bool IsChanged=>this.Origin is Origin.Inserted or Origin.Deleted;
        }
        private readonly Dictionary<string,Value> variables=new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> set=new(StringComparer.OrdinalIgnoreCase);
        private readonly List<List<Row>> scopes=[];
        private readonly List<MySqlTriggerStep> steps=[];
        private readonly HashSet<string> assigned=new(StringComparer.Ordinal),kept=new(StringComparer.Ordinal);
        private readonly List<string> before=[];
        private HashSet<string> read=new(StringComparer.Ordinal);
        private HashSet<(string Schema,string Table,string Column)> reads=[];
        // 今書いている UPDATE が書き込む行。
        private Row? target;
        // 自分の表をまとめて読める、書き込む行と変わった行のつながり。読めないときは null。
        private (string Column,string Key)[]? group;
        private bool checksEveryRow;
        private int aliases;

        internal MySqlTriggerText Write(SqlServerTriggerProgram program){
            var statements=program.Body;
            var guarded=false;
            // 「行が無ければ終わる」という決まった始まりと、失敗を記録する決まった TRY。どちらも、C# で動かせる形のときに確かめてある。
            if(statements is [{Kind:StatementKind.Declare},{Kind:StatementKind.SetVariable,Assignments:[{Name:var count,Value.Kind:ExpressionKind.RowCount}]},{Kind:StatementKind.If},{Kind:StatementKind.SetNoCount},..]){
                this.variables[count]=Value.Rows;
                statements=statements[4..];
                guarded=true;
            }
            if(statements is [{Kind:StatementKind.TryCatch,Steps:{} inner}]){statements=inner;}
            foreach(var statement in statements){this.Write(statement,conditional:false,rowOnly:false);}
            if(!guarded){this.RefuseFailure(statements,new(StringComparer.OrdinalIgnoreCase),empty:true,row:false);}
            if(this.checksEveryRow){this.RefuseFailure(statements,new(StringComparer.OrdinalIgnoreCase),empty:false,row:false);}
            foreach(var name in this.kept.Order(StringComparer.Ordinal).Reverse()){
                writer.body.Insert(0,"    IF NOT ("+this.Same(name)+") THEN "+Failure(50000,"列 "+(name.Length>60?name[..60]:name)+" の値を変える UPDATE は、MySQL ではトリガーが同じ結果にならないため、できません。")+" END IF;");
            }
            return new(this.before.Count==0?null:"BEGIN\n"+string.Concat(this.before.Select(static line=>"    "+line+"\n"))+"END",writer.body.Count==0?null:writer.Body([]),
                this.steps,this.assigned,this.read,[..this.kept.Order(StringComparer.Ordinal)],this.checksEveryRow);
        }
        private string Same(string name){
            var type=writer.ColumnType(schema,table.Name,name);
            string Side(string row)=>writer.RowKey(type,row+"."+writer.Quote(name),"比べる");
            return Side("NEW")+" <=> "+Side("OLD");
        }
        private static NotSupportedException Refused(string reason)=>new(reason);

        // ---- 文 ----
        private void Write(Statement statement,bool conditional,bool rowOnly){
            switch(statement){
                case{Kind:StatementKind.SetNoCount}:return;
                case{Kind:StatementKind.Declare,Variables:{} declared}:
                    foreach(var variable in declared){
                        var type=variable switch{
                            {Type:SqlDataTypeOption.Int,Special:null}=>"int",{Type:SqlDataTypeOption.SmallInt,Special:null}=>"smallint",
                            {Type:SqlDataTypeOption.TinyInt,Special:null}=>"tinyint",{Type:SqlDataTypeOption.DateTime,Special:null}=>"datetime",
                            _=>throw Refused("変数 "+variable.Name+" の型は、まだ書けません。")
                        };
                        this.variables[variable.Name]=Value.Plain;
                        writer.names[variable.Name]=Raw("v_"+variable.Name.TrimStart('@')).ToLowerInvariant();
                        writer.DeclareVariable(variable.Name,type);
                    }
                    return;
                case{Kind:StatementKind.Block,Steps:[{Kind:StatementKind.RaiseError,Arguments:[{Name:{}} format,_,{Integer:var state},..var arguments]},{Kind:StatementKind.Rollback}]}:this.Raise(format,state,arguments);return;
                case{Kind:StatementKind.Block,Steps:{} inner}:
                    foreach(var step in inner){this.Write(step,conditional,rowOnly);}
                    return;
                case{Kind:StatementKind.If,Predicate:{} predicate,Then:{} then}:this.If(this.Reduce(predicate),then,statement.Else,conditional,rowOnly);return;
            }
            if(rowOnly){throw Refused("変わった行のどれか1つの値を変数に入れ、その値で分かれてから書き込んでいます。SQL Server は1行分だけを見て全部の行を処理しますが、MySQL のトリガーは1行ずつ見るので、同じになりません。");}
            switch(statement){
                case{Kind:StatementKind.SetVariable,Assignments:[{XmlModify:false} assignment]}:
                    this.Step(null,default,[],false,()=>{
                        var value=this.Scalar(assignment.Value);
                        this.Assign(assignment.Name,this.UsesRow(assignment.Value)?Value.Row:Value.Plain);
                        writer.Set(assignment.Name,value);
                    });
                    return;
                case{Kind:StatementKind.SelectIntoVariables,Assignments:{} assignments,Relations:{} relations}:this.Select(assignments,relations,statement.Predicate);return;
                case{Kind:StatementKind.InsertFromInserted,Relations:[var into],Columns:{} columns,Arguments:{} values}:this.Insert(into,columns,values,statement);return;
                case{Kind:StatementKind.Update,Relations:[var updated],Assignments:{} assignments,Predicate:{} predicate}:this.Update(updated,assignments,statement.From,predicate,conditional);return;
                default:throw Refused("トリガーの中のこの文は、まだ書けません。 "+statement.Kind);
            }
        }
        private void Step((string Schema,string Table)? into,TriggerActionType kind,ImmutableArray<string> columns,bool repeats,Action write){
            this.reads=[];
            writer.called.Clear();
            var first=writer.body.Count;
            write();
            // 空の表から書き込む文は、書かない。
            if(into is not null&&writer.body.Count!=first||this.reads.Count!=0){this.steps.Add(new(into,kind,columns,this.reads,repeats));}
        }
        private void Assign(string name,Value value){
            // 1行ずつ動くと、前の行で入れた値が次の行に残らない。
            if(!this.set.Add(name)&&(value==Value.Row||this.variables.GetValueOrDefault(name)==Value.Row)){throw Refused("変わった行の値を、同じ変数 "+name+" に2回入れています。MySQL では、どの行の値が残るかが変わります。");}
            this.variables[name]=value;
        }
        private void Raise(Expression format,int state,ReadOnlySpan<Expression> arguments){
            if(!format.Unicode&&!format.Name!.All(char.IsAscii)){throw NotNational();}
            var parts=format.Name!.Split("%d",StringSplitOptions.None);
            var message=TextLiteral(parts[0]);
            var length=parts.Sum(static part=>part.Length);
            if(parts.Length>1){
                var items=new List<string>{message};
                for(var index=1;index<parts.Length;index++){
                    var name=arguments[index-1].Name!;
                    if(this.variables.GetValueOrDefault(name)==Value.Rows){throw CountsRows();}
                    length+=11;
                    items.Add("COALESCE(CAST("+writer.Parameter(name)+" AS CHAR),'(null)')");
                    items.Add(TextLiteral(parts[index]));
                }
                message="CONCAT("+string.Join(",",items)+")";
            }
            NativeExpression text=parts.Length==1?new NativeConstantExpression(parts[0]):this.Written(message,SqlTypeRules.NVarChar(length,null));
            writer.Throw(new NativeConstantExpression(50000),text,new NativeConstantExpression(state));
        }
        private void If(Expression condition,Statement then,Statement? otherwise,bool conditional,bool rowOnly){
            if(ReferenceEquals(condition,always)||ReferenceEquals(condition,never)){
                if((ReferenceEquals(condition,always)?then:otherwise) is{} only){this.Write(only,conditional,rowOnly);}
                return;
            }
            rowOnly|=this.UsesRow(condition);
            this.Step(null,default,[],false,()=>writer.Line("IF "+this.Text(this.Condition(condition))+" THEN"));
            Branch(then);
            if(otherwise is not null){
                writer.Line("ELSE");
                Branch(otherwise);
            }
            writer.Line("END IF;");

            void Branch(Statement statement){
                writer.indent++;
                var first=writer.body.Count;
                this.Write(statement,conditional:true,rowOnly);
                if(writer.body.Count==first){writer.Line("BEGIN END;");}
                writer.indent--;
            }
        }
        // UPDATE(列) と、変わった行の数は、書くときに決まる。MySQL のトリガーが動くのは、変わった行があるときだけ。
        private Expression Reduce(Expression condition){
            switch(condition){
                case{Kind:ExpressionKind.ColumnUpdated}:return action switch{
                    TriggerActionType.Insert=>always,TriggerActionType.Delete=>never,
                    _=>throw Refused("UPDATE("+condition.Name+") で、文の SET に書かれた列かを調べています。MySQL のトリガーから分かるのは、値が変わったかどうかだけです。たとえば、元と同じ値を書く UPDATE で、SQL Server はその中の処理をしますが、MySQL ではしないことになります。")
                };
                case{Kind:ExpressionKind.And or ExpressionKind.Or,Operands:[var left,var right]}:{
                    var (first,second)=(this.Reduce(left),this.Reduce(right));
                    var (decides,skips)=condition.Kind==ExpressionKind.And?(never,always):(always,never);
                    if(ReferenceEquals(first,decides)||ReferenceEquals(second,decides)){return decides;}
                    return ReferenceEquals(first,skips)?second:ReferenceEquals(second,skips)?first:condition with{Operands=[first,second]};
                }
                case{Kind:ExpressionKind.Not,Operands:[var operand]}:{
                    var inner=this.Reduce(operand);
                    return ReferenceEquals(inner,always)?never:ReferenceEquals(inner,never)?always:condition with{Operands=[inner]};
                }
                case{Kind:ExpressionKind.Compare,Operands:[{Kind:ExpressionKind.Variable,Name:{} name},{Kind:ExpressionKind.Integer,Integer:var number}]} when this.variables.GetValueOrDefault(name)==Value.Rows:
                    return condition.Comparison switch{
                        BooleanComparisonType.GreaterThan when number<=0=>always,BooleanComparisonType.GreaterThanOrEqualTo when number<=1=>always,
                        BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation when number<=0=>always,
                        BooleanComparisonType.Equals when number<=0=>never,BooleanComparisonType.LessThan when number<=1=>never,BooleanComparisonType.LessThanOrEqualTo when number<=0=>never,
                        _=>throw CountsRows()
                    };
                default:return condition;
            }
        }
        private static NotSupportedException CountsRows()=>Refused("1つの文で何行が変わったかを使っています。MySQL のトリガーは1行ずつ動き、全部で何行かが分かりません。たとえば、3行を直す UPDATE で、SQL Server は 3 と数えますが、MySQL では 1 が3回になります。");
        private static NotSupportedException NotNational()=>Refused("N の付いていない文字の定数に、英数字と記号のほかの文字があります。SQL Server では、文字コードによって値が変わります。");
        private bool UsesRow(Expression expression)=>expression is{Kind:ExpressionKind.Variable,Name:{} name}?this.variables.GetValueOrDefault(name)==Value.Row:expression.Operands?.Any(this.UsesRow)==true;

        // ---- 1行も無いとき ----
        // 0行の文と、相手の行が無い行では、SQL Server は変数が NULL のまま続きを動かす。MySQL とは、失敗するかどうかが変わる。
        /// <param name="empty">変わった行が無いときか。false なら、値を取る相手の行が無いとき。</param>
        /// <param name="row">変わった行の値で分かれた中か。</param>
        private void RefuseFailure(IEnumerable<Statement> statements,Dictionary<string,int?> values,bool empty,bool row){
            foreach(var statement in statements){
                switch(statement){
                    case{Kind:StatementKind.Declare,Variables:{} declared}:
                        foreach(var variable in declared){values[variable.Name]=null;}
                        break;
                    case{Kind:StatementKind.SetVariable,Assignments:[var assignment]}:values.Remove(assignment.Name);break;
                    case{Kind:StatementKind.SelectIntoVariables,Assignments:{} assignments,Relations:{} relations}:
                        foreach(var assignment in assignments){
                            if(assignment.Value.Kind==ExpressionKind.CountAll&&empty&&relations.Any(IsChangedName)){values[assignment.Name]=0;}
                            else if(!relations.Any(IsChangedName)||!empty&&this.variables[assignment.Name]!=Value.Row){values.Remove(assignment.Name);}
                        }
                        break;
                    case{Kind:StatementKind.Block,Steps:[{Kind:StatementKind.RaiseError},{Kind:StatementKind.Rollback}]} when empty||row:
                        throw Refused(empty?"1行も変わらない文でも、エラーを出すことがあります。MySQL のトリガーは、変わった行が無ければ動きません。トリガーの初めで、変わった行が無ければ終わるようにしてください。"
                            :"変わった行の相手が別の表に無いとき、エラーを出すことがあります。何行かをまとめて書くと、SQL Server は相手のあった行の値で調べ、MySQL は相手の無い行も調べるので、同じになりません。");
                    case{Kind:StatementKind.Block,Steps:{} inner}:this.RefuseFailure(inner,values,empty,row);break;
                    case{Kind:StatementKind.If,Predicate:{} predicate,Then:{} then}:{
                        var (yes,no)=Outcome(predicate,values);
                        var inside=row||this.UsesRow(predicate);
                        if(yes){this.RefuseFailure([then],new(values,values.Comparer),empty,inside);}
                        if(no&&statement.Else is{} otherwise){this.RefuseFailure([otherwise],new(values,values.Comparer),empty,inside);}
                        // 分かれ道で入れた値は、分からない物として続ける。
                        foreach(var name in new[]{then,statement.Else}.OfType<Statement>().SelectMany(Assigned)){values.Remove(name);}
                        break;
                    }
                }
            }
        }
        private static IEnumerable<string> Assigned(Statement statement)=>(statement.Kind is StatementKind.SetVariable or StatementKind.SelectIntoVariables?statement.Assignments??[]:[]).Select(static item=>item.Name)
            .Concat((statement.Steps??[]).Concat(new[]{statement.Then,statement.Else}.OfType<Statement>()).SelectMany(Assigned));
        // 真になりうるかと、真にならないこと(偽か、分からない)がありうるか。値の分からない変数は、values に無い。
        private static (bool Yes,bool No) Outcome(Expression condition,Dictionary<string,int?> values){
            var result=Read(condition);
            return((result&1)!=0,(result&6)!=0);

            // 1 は真、2 は偽、4 は NULL。
            int Read(Expression part)=>part switch{
                {Kind:ExpressionKind.And,Operands:[var left,var right]}=>Both(Read(left),Read(right)),
                {Kind:ExpressionKind.Or,Operands:[var left,var right]}=>Turned(Both(Turned(Read(left)),Turned(Read(right)))),
                {Kind:ExpressionKind.Not,Operands:[var operand]}=>Turned(Read(operand)),
                {Kind:ExpressionKind.IsNull,Operands:[var operand]}=>Known(operand,out var value)?value is null?1:2:3,
                {Kind:ExpressionKind.IsNotNull,Operands:[var operand]}=>Known(operand,out var value)?value is null?2:1:3,
                {Kind:ExpressionKind.Compare,Operands:[var left,var right]}=>Compared(part.Comparison,left,right),
                {Kind:ExpressionKind.Between or ExpressionKind.NotBetween,Operands:[var operand,_,_]} when Known(operand,out var value)&&value is null=>4,
                _=>7
            };
            int Compared(BooleanComparisonType comparison,Expression left,Expression right){
                var (first,second)=(Known(left,out var one),Known(right,out var two));
                if(first&&one is null||second&&two is null){return 4;}
                if(!first||!second){return 7;}
                return comparison switch{
                    BooleanComparisonType.Equals=>one==two,BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation=>one!=two,
                    BooleanComparisonType.LessThan=>one<two,BooleanComparisonType.LessThanOrEqualTo=>one<=two,BooleanComparisonType.GreaterThan=>one>two,BooleanComparisonType.GreaterThanOrEqualTo=>one>=two,
                    _=>throw new InvalidOperationException()
                }?1:2;
            }
            bool Known(Expression part,out int? value){
                value=part.Integer;
                return part.Kind switch{ExpressionKind.Integer=>true,ExpressionKind.Variable=>values.TryGetValue(part.Name!,out value),_=>false};
            }
            static int Turned(int part)=>part&4|(part&1)<<1|(part&2)>>1;
            static int Both(int left,int right){
                var result=0;
                foreach(var one in new[]{1,2,4}.Where(bit=>(left&bit)!=0)){
                    foreach(var two in new[]{1,2,4}.Where(bit=>(right&bit)!=0)){result|=one==2||two==2?2:one==4||two==4?4:1;}
                }
                return result;
            }
        }

        // ---- 表と行 ----
        private static bool IsChangedName(Relation relation)=>relation.Schema is null&&(relation.Name.Equals("inserted",StringComparison.OrdinalIgnoreCase)||relation.Name.Equals("deleted",StringComparison.OrdinalIgnoreCase));
        // 追加に消した行は無く、削除に入れた行は無い。SQL Server では、どちらも空の表になる。
        private bool IsEmpty(Relation relation)=>IsChangedName(relation)&&(action==TriggerActionType.Insert&&relation.Name.Equals("deleted",StringComparison.OrdinalIgnoreCase)
            ||action==TriggerActionType.Delete&&relation.Name.Equals("inserted",StringComparison.OrdinalIgnoreCase));
        private bool IsOwn(string owner,TableCatalog item)=>owner==schema&&item.Name==table.Name;
        private (string Schema,TableCatalog Table) Find(string? owner,string name){
            foreach(var item in writer.source.Catalog?.Schemas??[]){
                if(item.Name.Equals(owner??"dbo",StringComparison.OrdinalIgnoreCase)&&item.Tables.FirstOrDefault(found=>found.Name.Equals(name,StringComparison.OrdinalIgnoreCase)) is{} table){return(item.Name,table);}
            }
            throw Refused("トリガーの使う表 "+(owner??"dbo")+"."+name+" を、書き出しません。");
        }
        private Row Open(Relation relation){
            if(IsChangedName(relation)){
                var inserted=relation.Name.Equals("inserted",StringComparison.OrdinalIgnoreCase);
                return new(schema,table,inserted?"NEW":"OLD",relation.Alias??relation.Name,null,inserted?Origin.Inserted:Origin.Deleted);
            }
            var (owner,found)=this.Find(relation.Schema,relation.Name);
            return new(owner,found,FormattableString.Invariant($"r{++this.aliases}"),relation.Alias??relation.Name,relation.Alias is null?owner:null,this.IsOwn(owner,found)?Origin.Own:Origin.Table);
        }
        private (string Schema,TableCatalog Table) Target(Relation relation,IEnumerable<string> columns){
            var (owner,found)=this.Find(relation.Schema??throw Refused("書き込む表のスキーマが決まりません。 "+relation.Name),relation.Name);
            foreach(var name in columns){
                if(found.Columns.FirstOrDefault(column=>column.Name==name) is not{IsIdentity:false,ComputedDefinition:null}){throw Refused("番号の列か計算列へ、値を書き込んでいます。 "+found.Name+"."+name);}
            }
            return(owner,found);
        }
        private static IEnumerable<Expression> Parts(Expression? condition)=>condition switch{
            null=>[],
            {Kind:ExpressionKind.And,Operands:{} both}=>both.SelectMany(Parts),
            _=>[condition]
        };
        private static (List<Relation> Tables,List<Expression> Conditions) Flat(FromItem? from){
            var (tables,conditions)=(new List<Relation>(),new List<Expression>());
            Read(from);
            return(tables,conditions);

            void Read(FromItem? item){
                if(item is null){return;}
                if(item.Table is{} table){tables.Add(table);return;}
                Read(item.Left);
                Read(item.Right);
                conditions.AddRange(Parts(item.On));
            }
        }
        /// <summary>FROM の行を並べ、変わった行を NEW と OLD にする。変わった行が無ければ null。</summary>
        private List<Row>? From(IEnumerable<Relation> relations,IReadOnlyList<Expression> conditions){
            var list=relations.ToArray();
            if(list.Any(this.IsEmpty)){return null;}
            var rows=this.scopes[^1];
            foreach(var relation in list){rows.Add(this.Open(relation));}
            var (inserted,deleted)=(rows.Where(static row=>row.Origin==Origin.Inserted).ToArray(),rows.Where(static row=>row.Origin==Origin.Deleted).ToArray());
            if(inserted.Length>1||deleted.Length>1){throw Refused("変わった行どうしを組み合わせています。MySQL のトリガーからは、いま動いている1行しか見えません。");}
            if(inserted.Length==1&&deleted.Length==1){
                if(!this.SameKey(inserted[0],deleted[0],conditions)){throw Refused("inserted と deleted を、主キーで結んでいません。MySQL のトリガーからは、いま動いている1行の、変わる前と後しか見えません。");}
                this.kept.UnionWith(table.PrimaryKey!.Columns.Select(static column=>column.Name));
            }
            // 主キーで結んだ自分の表の行は、いま書いた行そのもの。
            foreach(var row in rows.Where(row=>row.Origin==Origin.Own&&row!=this.target)){
                if(inserted.Length!=1||!this.SameKey(row,inserted[0],conditions)){throw ReadsOwn();}
                (row.Origin,row.Alias)=(Origin.Inserted,"NEW");
            }
            return rows;
        }
        private static NotSupportedException ReadsOwn()=>Refused("トリガーのある表の、ほかの行を読んでいます。MySQL のトリガーは1行ずつ動くので、同じ文で変わる残りの行は、まだ変わる前の値です。たとえば、3行を直す UPDATE で合計を求めると、1行目では残りの2行が古いままの合計になります。");
        private IEnumerable<((Row Row,string Name) Left,(Row Row,string Name) Right)> Equalities(IEnumerable<Expression> conditions){
            foreach(var condition in conditions){
                if(condition is{Kind:ExpressionKind.Compare,Comparison:BooleanComparisonType.Equals,Operands:[{Kind:ExpressionKind.Column} left,{Kind:ExpressionKind.Column} right]}
                    &&this.Column(left) is var one&&this.Column(right) is var two&&this.SameText(one,two)){
                    yield return(one,two);
                    yield return(two,one);
                }
            }
        }
        // 文字は、照合順序が同じ列どうしだけを、同じ1行を選ぶ条件と見る。
        private bool SameText((Row Row,string Name) left,(Row Row,string Name) right){
            var (one,two)=(writer.ColumnType(left.Row.Schema,left.Row.Table.Name,left.Name),writer.ColumnType(right.Row.Schema,right.Row.Table.Name,right.Name));
            return !SqlTypeRules.IsString(one)&&!SqlTypeRules.IsString(two)||SqlTypeRules.IsString(one)&&SqlTypeRules.IsString(two)&&writer.Collation(one)==writer.Collation(two);
        }
        private bool SameKey(Row left,Row right,IReadOnlyList<Expression> conditions)=>
            table.PrimaryKey is{} key&&key.Columns.All(column=>this.Equalities(conditions).Any(pair=>pair.Left==(left,column.Name)&&pair.Right==(right,column.Name)));
        /// <summary>known の行が決まれば、どの行も1つに決まるか。</summary>
        private bool IsSingle(Row row,HashSet<Row> known,IReadOnlyList<Expression> conditions){
            var fixedRows=new HashSet<Row>(known);
            var pairs=this.Equalities(conditions).ToArray();
            var constants=conditions.Where(static condition=>condition is{Kind:ExpressionKind.Compare,Comparison:BooleanComparisonType.Equals}).SelectMany(static condition=>new[]{(condition.Operands![0],condition.Operands[1]),(condition.Operands[1],condition.Operands[0])})
                .Where(static pair=>pair.Item1.Kind==ExpressionKind.Column&&pair.Item2.Kind is ExpressionKind.Integer or ExpressionKind.Text or ExpressionKind.Variable).Select(pair=>this.Column(pair.Item1)).ToArray();
            while(!fixedRows.Contains(row)){
                var next=this.scopes[^1].FirstOrDefault(item=>!fixedRows.Contains(item)&&item.Table.PrimaryKey is{} key
                    &&key.Columns.All(column=>constants.Contains((item,column.Name))||pairs.Any(pair=>pair.Left==(item,column.Name)&&fixedRows.Contains(pair.Right.Row))));
                if(next is null){return false;}
                fixedRows.Add(next);
            }
            return true;
        }
        private (Row Row,string Name) Column(Expression column){
            for(var index=this.scopes.Count-1;index>=0;index--){
                var found=(from row in this.scopes[index]
                    where column.Qualifier is null?!row.Qualifier.StartsWith('#'):row.Qualifier.Equals(column.Qualifier,StringComparison.OrdinalIgnoreCase)
                        &&(column.Schema is null||row.QualifierSchema?.Equals(column.Schema,StringComparison.OrdinalIgnoreCase)==true)
                    from own in row.Table.Columns
                    where own.Name.Equals(column.Name,StringComparison.OrdinalIgnoreCase)
                    select (row,own.Name)).ToArray();
                if(found.Length==1){return found[0];}
                if(found.Length>1){throw Refused("列 "+column.Name+" が、どの表の列か決まりません。");}
            }
            throw Refused("列 "+column.Name+" が見つかりません。");
        }
        // 式の読む列。内側の問い合わせの列は、その中で決まる。
        private IEnumerable<(Row Row,string Name)> Columns(Expression expression){
            if(expression.Kind==ExpressionKind.Column){return [this.Column(expression)];}
            if(expression.Kind!=ExpressionKind.SelectValue||IsChangedName(expression.Source!)){return (expression.Operands??[]).SelectMany(this.Columns).ToArray();}
            this.scopes.Add([this.Open(expression.Source!)]);
            try{return expression.Operands!.SelectMany(this.Columns).ToArray();}finally{this.scopes.RemoveAt(this.scopes.Count-1);}
        }
        private string Joined(IEnumerable<Row> rows)=>string.Join(" JOIN ",rows.Select(row=>{
            if(row!=this.target){this.ReadRows(row);}
            return writer.Relation(row.Schema,row.Table.Name)+writer.As(row.Alias);
        }));
        // 列を読まなくても、行の数や有る無しを読んでいる。列の名前を空にして覚える。
        private void ReadRows(Row row)=>this.reads.Add((row.Schema,row.Table.Name,""));
        private string Where(IReadOnlyList<Expression> conditions)=>conditions.Count==0?"":" WHERE "+string.Join(" AND ",conditions.Select(condition=>this.Text(this.Condition(condition))));
        private string FromText(IEnumerable<Row> rows,string where)=>this.Joined(rows.Where(static row=>row.Origin==Origin.Table)) is{Length:>0} text?" FROM "+text+where:where.Length==0?"":" FROM DUAL"+where;
        private void InScope(Action write){
            this.scopes.Add([]);
            try{write();}finally{this.scopes.RemoveAt(this.scopes.Count-1);}
        }

        // ---- 変数へ入れる SELECT ----
        private void Select(Assignment[] assignments,Relation[] relations,Expression? predicate)=>this.InScope(()=>this.Step(null,default,[],false,()=>{
            if(assignments is [{Name:var name,Value.Kind:ExpressionKind.CountAll}]&&relations is [var only]&&IsChangedName(only)&&predicate is null){
                this.Assign(name,this.IsEmpty(only)?Value.Plain:Value.Rows);
                if(this.IsEmpty(only)){writer.Line("SET "+writer.Parameter(name)+"=0;");}
                return;
            }
            Expression[] conditions=[..Parts(predicate)];
            // 行が無ければ、変数は変わらない。
            if(this.From(relations,conditions) is not{} rows){return;}
            var known=rows.Where(static row=>row.IsChanged).ToHashSet();
            var aggregates=assignments.Any(static assignment=>Aggregates(assignment.Value));
            if(aggregates&&known.Count!=0){throw CountsRows();}
            if(!aggregates&&!rows.All(row=>this.IsSingle(row,known,conditions))){throw Refused("変数へ入れる SELECT の行が、1つに決まりません。どの行の値になるかは、SQL Server でも決まっていません。");}
            this.checksEveryRow|=known.Count!=0;
            var values=assignments.Select(assignment=>{
                var value=this.Scalar(assignment.Value);
                _=writer.types.Of(value);
                return writer.ConvertTo(value,null,writer.types.Variables[assignment.Name]);
            }).ToArray();
            var where=this.Where(conditions);
            if(assignments.Any(assignment=>assignment.Value.Operands is not null&&this.UsesRow(assignment.Value))||conditions.Any(this.UsesRow)){throw Refused("変わった行の値を入れた変数で、もう一度変数へ入れる行を選んでいます。");}
            foreach(var assignment in assignments){this.Assign(assignment.Name,known.Count!=0?Value.Row:Value.Plain);}
            writer.Line("SELECT "+string.Join(",",values)+" INTO "+string.Join(",",assignments.Select(assignment=>writer.Parameter(assignment.Name)))+this.FromText(rows,where)+";");
        }));
        private static bool Aggregates(Expression expression)=>expression.Kind is ExpressionKind.CountAll or ExpressionKind.Sum||expression.Kind!=ExpressionKind.SelectValue&&expression.Operands?.Any(Aggregates)==true;

        // ---- 書き込み ----
        private void RefuseRowVariables(IEnumerable<Expression> expressions){
            if(expressions.Any(this.UsesRow)){throw Refused("変わった行のどれか1つの値を変数に入れて、それを書き込んでいます。SQL Server は最後に読んだ1行の値だけを使いますが、MySQL のトリガーは1行ずつ書くので、同じになりません。");}
        }
        private static NotSupportedException IgnoresRows(string name)=>Refused("変わった行と関係なく、"+name+" へ書き込んでいます。SQL Server は1つの文につき1回だけ書きますが、MySQL は変わった行の数だけ書きます。");
        private static bool IsSelfReferenced(string owner,TableCatalog item)=>item.ForeignKeys.Any(key=>!key.IsDisabled&&key.ReferencedSchema==owner&&key.ReferencedTable==item.Name);
        private void Insert(Relation relation,string[] columns,Expression[] values,Statement statement)=>this.InScope(()=>{
            var (owner,into)=this.Target(relation,columns);
            if(this.IsOwn(owner,into)){throw Refused("トリガーのある表そのものへ、行を足しています。MySQL は、文が書いている表を、トリガーから書き換えられません(エラー 1442)。");}
            if(IsSelfReferenced(owner,into)){throw Refused("自分を参照する表 "+into.Name+" へ足しています。MySQL は外部キーを1行ごとに確かめるので、途中でエラーになることがあります。");}
            writer.RefuseLostDefault(owner,into.Name,columns);
            this.Step((owner,into.Name),TriggerActionType.Insert,[..columns],false,()=>{
                var (relations,conditions)=Flat(statement.From??new(Table:new("inserted",null,null)));
                conditions.AddRange(Parts(statement.Predicate));
                if(this.From(relations,conditions) is not{} rows){return;}
                if(!rows.Any(static row=>row.IsChanged)){throw IgnoresRows(into.Name);}
                this.RefuseRowVariables([..values,..conditions]);
                var items=columns.Select((column,index)=>this.Stored(values[index],owner,into.Name,column)).ToArray();
                var where=this.Where(conditions);
                if(this.reads.Any(item=>item.Schema==owner&&item.Table==into.Name)){throw Refused("書き込む表 "+into.Name+" を、同じ文で読んでいます。MySQL は1行ずつ書くので、前の行で足した分まで読んでしまいます。");}
                writer.Line("INSERT INTO "+writer.Relation(owner,into.Name)+" ("+writer.ColumnList(columns)+") SELECT "+string.Join(",",items)+this.FromText(rows,where)+";");
            });
        });
        private void Update(Relation relation,Assignment[] assignments,FromItem? from,Expression predicate,bool conditional)=>this.InScope(()=>{
            if(assignments.Any(static assignment=>assignment.XmlModify)){throw Refused("xml の中身を書き換える UPDATE(modify)は、MySQL にありません。");}
            var (owner,updated)=this.Target(relation,assignments.Select(static assignment=>assignment.Name));
            string[] columns=[..assignments.Select(static assignment=>assignment.Name)];
            var own=this.IsOwn(owner,updated);
            foreach(var column in columns){this.RefuseKey(owner,updated,column);}
            var row=this.target=new(owner,updated,own?"NEW":FormattableString.Invariant($"r{++this.aliases}"),relation.Name,owner,own?Origin.Own:Origin.Table);
            this.scopes[^1].Add(row);
            try{
                var (relations,conditions)=Flat(from);
                conditions.AddRange(Parts(predicate));
                // 「列 IN (SELECT 列 FROM inserted)」は、変わった行と結ぶのと同じ行を選ぶ。
                var joined=false;
                for(var index=0;index<conditions.Count;index++){
                    if(conditions[index] is not{Kind:ExpressionKind.InSubquery,Operands:[var value,{Source:{} source,Operands:[var item,..var filter]}]}||!IsChangedName(source)){continue;}
                    if(this.IsEmpty(source)){return;}
                    if(joined||relations.Any(IsChangedName)){throw Refused("変わった行を、1つの UPDATE の中で2回読んでいます。MySQL のトリガーからは、いま動いている1行しか見えません。");}
                    joined=true;
                    var opened=this.Open(source);
                    var inner=new Row(opened.Schema,opened.Table,opened.Alias,changed,null,opened.Origin);
                    this.scopes[^1].Add(inner);
                    conditions[index]=new(ExpressionKind.Compare,Operands:[value,Bind(item,source)]);
                    conditions.InsertRange(index+1,filter.SelectMany(Parts).Select(part=>Bind(part,source)));
                }
                if(this.From(relations,conditions) is not{} rows){return;}
                if(!rows.Any(static item=>item.IsChanged)){throw IgnoresRows(updated.Name);}
                Expression[] values=[..assignments.Select(static assignment=>assignment.Value)];
                this.RefuseRowVariables([..values,..conditions]);
                if(columns.Any(column=>assignments.Any(assignment=>assignment.Name!=column&&this.Columns(assignment.Value).Contains((row,column))))){throw Refused("1つの UPDATE で、書き換える列を、ほかの列の値にも使っています。MySQL は左から順に書き換えるので、書き換えた後の値を読んでしまいます。 "+updated.Name);}
                if(own){this.UpdateOwn(row,assignments,conditions,conditional);}else{this.UpdateOther(row,assignments,columns,rows,conditions);}
            }finally{(this.target,this.group)=(null,null);}
        });
        private Expression Bind(Expression expression,Relation source){
            if(expression.Kind is ExpressionKind.SelectValue or ExpressionKind.InSubquery){throw Refused("変わった行を選ぶ問い合わせの中に、別の問い合わせがあります。");}
            var name=source.Alias??source.Name;
            if(expression.Kind==ExpressionKind.Column&&expression.Schema is null&&(expression.Qualifier is null?table.Columns.Any(column=>column.Name.Equals(expression.Name,StringComparison.OrdinalIgnoreCase)):expression.Qualifier.Equals(name,StringComparison.OrdinalIgnoreCase))){
                return expression with{Qualifier=changed};
            }
            return expression.Operands is{} operands?expression with{Operands=[..operands.Select(operand=>this.Bind(operand,source))]}:expression;
        }
        private void RefuseKey(string owner,TableCatalog updated,string column){
            if(writer.source.IsUnique(owner,updated.Name,column)||updated.PrimaryKey?.Columns.Any(item=>item.Name==column)==true
                ||(writer.source.Catalog?.Schemas??[]).SelectMany(static item=>item.Tables).SelectMany(static item=>item.ForeignKeys).Any(key=>!key.IsDisabled&&key.ReferencedSchema==owner&&key.ReferencedTable==updated.Name&&key.Columns.Any(pair=>pair.ReferencedColumn==column||IsSelfReferenced(owner,updated)&&pair.Column==column))){
                throw Refused("キーの列を書き換えています。MySQL は重なりと外部キーを1行ごとに確かめるので、途中でエラーになることがあります。 "+updated.Name+"."+column);
            }
        }
        private void UpdateOther(Row row,Assignment[] assignments,string[] columns,List<Row> rows,List<Expression> conditions){
            var changes=rows.Where(static item=>item.IsChanged).ToArray();
            var links=this.Equalities(conditions).Where(pair=>pair.Left.Row==row&&pair.Right.Row.IsChanged).Select(static pair=>(Column:pair.Left.Name,Key:pair.Right.Name)).Distinct().ToArray();
            // 主キーで結んでいれば、書き込む行ごとに、変わった行は1つだけ。
            var repeats=!(table.PrimaryKey is{} key&&key.Columns.All(column=>links.Any(link=>link.Key==column.Name)));
            var others=conditions.Where(condition=>this.Columns(condition).Any(static item=>item.Row.IsChanged)).Count(condition=>!this.Equalities([condition]).Any(pair=>pair.Left.Row==row&&pair.Right.Row.IsChanged));
            this.group=changes.Length==1&&links.Length!=0&&others==0&&(changes[0].Origin==Origin.Inserted||action==TriggerActionType.Delete)?links:null;
            if(repeats){
                if(assignments.Any(assignment=>this.Columns(assignment.Value).Any(static item=>item.Row.IsChanged))){throw Refused("書き換える1行に、変わった行が2つ以上あることがあり、どの行の値になるかが決まりません。変わった行の主キーで結んでください。 "+row.Table.Name);}
                if(assignments.Select(static assignment=>assignment.Value).Concat(conditions).Any(value=>this.Columns(value).Any(item=>item.Row==row&&columns.Contains(item.Name)))){
                    throw Refused("同じ1行を、2回以上書き換えることがあります。たとえば、1を足す UPDATE で、SQL Server は1回だけ足しますが、MySQL は変わった行の数だけ足します。変わった行の主キーで結んでください。 "+row.Table.Name);
                }
            }
            var known=rows.Where(item=>item==row||item.IsChanged&&!repeats).ToHashSet();
            if(assignments.SelectMany(assignment=>this.Columns(assignment.Value)).Any(item=>rows.Contains(item.Row)&&!this.IsSingle(item.Row,known,conditions))){throw Refused("書き換える1行に、値の元の行が2つ以上あることがあり、どの行の値になるかが決まりません。 "+row.Table.Name);}
            this.Step((row.Schema,row.Table.Name),TriggerActionType.Update,[..columns],repeats,()=>{
                var values=assignments.Select(assignment=>row.Alias+"."+writer.Quote(assignment.Name)+"="+this.Stored(assignment.Value,row.Schema,row.Table.Name,assignment.Name)).ToArray();
                this.group=null;
                var where=this.Where(conditions);
                // FROM にもう一度書いた表は、SQL Server では書き換える表そのものになる。
                if(rows.Any(item=>item!=row&&(item.Schema,item.Table.Name)==(row.Schema,row.Table.Name))){throw Refused("書き換える表 "+row.Table.Name+" を、FROM でもう一度読んでいます。");}
                writer.Line("UPDATE "+this.Joined(rows.Where(static item=>item.Origin==Origin.Table))+" SET "+string.Join(",",values)+where+";");
            });
        }
        // MySQL は、文が書いている表を、トリガーから書き換えられない。いま書く行だけを直すのなら、書く前に NEW を直すのと同じ。
        private void UpdateOwn(Row row,Assignment[] assignments,List<Expression> conditions,bool conditional){
            var changes=this.scopes[^1].Where(item=>item!=row).ToArray();
            if(changes is not [{Origin:Origin.Inserted} inserted]||!this.SameKey(row,inserted,conditions)){
                throw Refused("トリガーのある表の、いま変わった行のほかの行も書き換えることがあります。MySQL は、文が書いている表を、トリガーから書き換えられません(エラー 1442)。");
            }
            if(conditional){throw Refused("条件で分かれた中で、トリガーのある表の行を書き換えています。MySQL では行を書く前に直すので、条件を先に調べられません。");}
            conditions=[..conditions.Where(condition=>!this.Equalities([condition]).Any(pair=>pair.Left.Row==row&&pair.Right.Row==inserted&&pair.Left.Name==pair.Right.Name&&table.PrimaryKey!.Columns.Any(column=>column.Name==pair.Left.Name)))];
            var used=assignments.Select(static assignment=>assignment.Value).Concat(conditions).SelectMany(this.Columns).Select(item=>table.Columns.Single(column=>column.Name==item.Name)).ToArray();
            if(used.FirstOrDefault(column=>this.assigned.Contains(column.Name)) is{} earlier){throw Refused("先に書き換えた列 "+earlier.Name+" を、次の UPDATE で読んでいます。");}
            if(used.FirstOrDefault(static column=>column.ComputedDefinition is not null||column.IsIdentity) is{} late&&(late.ComputedDefinition is not null||action==TriggerActionType.Insert)){throw Refused("行を書き終えるまで値の決まらない列 "+late.Name+" を読んでいます。");}
            var (after,reading)=(this.read,this.reads);
            (this.read,this.reads)=(new(StringComparer.Ordinal),[]);
            try{
                writer.called.Clear();
                var expressions=assignments.Select(static assignment=>assignment.Value).Concat(conditions).ToArray();
                if(expressions.Any(UsesVariable)){throw Refused("変数の値で、トリガーのある表の行を書き換えています。MySQL では行を書く前に直すので、変数がまだ決まっていません。");}
                var lines=new List<string>();
                foreach(var assignment in assignments){
                    var column=table.Columns.Single(item=>item.Name==assignment.Name);
                    this.RefuseRule(column);
                    var name="NEW."+writer.Quote(column.Name);
                    // 書く前に直すと、入れてはいけない NULL が、エラーにならずに通ってしまう。
                    if(!column.Type.IsNullable){
                        if(action==TriggerActionType.Insert&&(column.DefaultDefinition is null||writer.DefaultProblem(schema,table,column) is not null)){throw Refused("必ず値の要る列 "+column.Name+" を書き換えています。MySQL では行を書く前に直すので、値を書き忘れた INSERT も通ってしまいます。");}
                        this.before.Add("IF "+name+" IS NULL THEN SIGNAL SQLSTATE '23000' SET MYSQL_ERRNO=1048,MESSAGE_TEXT="+TextLiteral("列 "+(column.Name.Length>60?column.Name[..60]:column.Name)+" には NULL を入れられません。")+"; END IF;");
                    }
                    lines.Add("SET "+name+"="+this.Stored(assignment.Value,schema,table.Name,column.Name)+";");
                }
                if(this.reads.Count!=0){throw Refused("ほかの表の値で、トリガーのある表の行を書き換える形は、まだ書けません。");}
                if(conditions.Count!=0){lines=["IF "+string.Join(" AND ",conditions.Select(condition=>this.Text(this.Condition(condition))))+" THEN "+string.Join(" ",lines)+" END IF;"];}
                this.before.AddRange(lines);
            }finally{(this.read,this.reads)=(after,reading);}
            this.assigned.UnionWith(assignments.Select(static assignment=>assignment.Name));
        }
        private static bool UsesVariable(Expression expression)=>expression.Kind==ExpressionKind.Variable||expression.Operands?.Any(UsesVariable)==true;
        // 元の文の値も決まりに合っていなければならないが、書く前に直すと、直した後の値だけが確かめられる。
        private void RefuseRule(ColumnCatalog column){
            var name="["+column.Name.Replace("]","]]",StringComparison.Ordinal)+"]";
            if(table.ForeignKeys.Any(key=>!key.IsDisabled&&key.Columns.Any(pair=>pair.Column==column.Name))||table.CheckConstraints.Any(check=>check.Definition.Contains(name,StringComparison.OrdinalIgnoreCase))
                ||table.Columns.Any(item=>item.ComputedDefinition?.Contains(name,StringComparison.OrdinalIgnoreCase)==true)){
                throw Refused("CHECK か外部キーか計算列で使う列 "+column.Name+" を書き換えています。MySQL では行を書く前に直すので、元の文の値が決まりに合うかを確かめられません。");
            }
        }

        // ---- 式 ----
        private string Text(NativeExpression expression){
            _=writer.types.Of(expression);
            return writer.Expression(expression);
        }
        private string Stored(Expression value,string owner,string into,string column){
            var expression=this.Scalar(value);
            _=writer.types.Of(expression);
            return writer.Stored(expression,writer.Expression(expression),writer.ColumnType(owner,into,column));
        }
        // 書き終えた式を、型の付いた引数として、外側の式の中で使う。
        private NativeParameterExpression Written(string text,SqlTypeDescriptor type){
            var name=FormattableString.Invariant($"#{++this.aliases}");
            writer.types.Variables[name]=type;
            writer.parameters[name]=text;
            return new(name);
        }
        private NativeParameterExpression Read(Expression column){
            var (row,name)=this.Column(column);
            if(row.Origin==Origin.Table){this.reads.Add((row.Schema,row.Table.Name,name));}
            else if(row.Origin!=Origin.Deleted){this.read.Add(name);}
            return this.Written(row.Alias+"."+writer.Quote(name),writer.ColumnType(row.Schema,row.Table.Name,name));
        }
        private NativeExpression Scalar(Expression expression){
            switch(expression){
                case{Kind:ExpressionKind.Integer}:return new NativeConstantExpression(expression.Integer);
                case{Kind:ExpressionKind.Text,Name:{} text}:return expression.Unicode||text.All(char.IsAscii)?new NativeConstantExpression(text):throw NotNational();
                case{Kind:ExpressionKind.Variable,Name:{} name} when this.variables.TryGetValue(name,out var value):return value==Value.Rows?throw CountsRows():new NativeParameterExpression(name);
                case{Kind:ExpressionKind.Column}:return this.Read(expression);
                case{Kind:ExpressionKind.Add,Operands:[var left,var right]}:{
                    var (first,second)=(this.Scalar(left),this.Scalar(right));
                    var joins=writer.types.Of(first) is{} one&&writer.types.Of(second) is{} two&&SqlTypeRules.IsString(one)&&SqlTypeRules.IsString(two);
                    return new NativeSqlOperator(joins?"Concat":"Add",[first,second]);
                }
                case{Kind:ExpressionKind.Convert,Operands:[var operand],Type:SqlServerTriggerProgram.SpecialType.NVarCharMax or SqlServerTriggerProgram.SpecialType.SysName}:
                    return new NativeSqlConversion(expression.Type==SqlServerTriggerProgram.SpecialType.SysName?"nvarchar(128)":"nvarchar(max)",this.Scalar(operand));
                case{Kind:ExpressionKind.GetDate}:return new NativeSqlOperator("Function",[new NativeConstantExpression("GETDATE")]);
                case{Kind:ExpressionKind.CountAll}:return new NativeGroupedAggregate("COUNT",null,false);
                case{Kind:ExpressionKind.Sum,Operands:[var operand]}:return new NativeGroupedAggregate("SUM",this.Scalar(operand),false);
                case{Kind:ExpressionKind.ScalarFunction,Schema:{} owner,Name:{} name}:
                    if(ReadsTables(owner,name)){throw Refused("表を読む関数 "+owner+"."+name+" を呼んでいます。MySQL のトリガーは1行ずつ動くので、途中まで書いた表を読むことがあります。");}
                    return new NativeScalarCall(owner,name,[]);
                case{Kind:ExpressionKind.SelectValue}:{
                    var (text,type)=this.Inner(expression);
                    return this.Written("("+text+")",type);
                }
                default:throw Refused("トリガーの中のこの式は、まだ書けません。 "+expression.Kind);
            }
        }
        private bool ReadsTables(string owner,string name){
            var visited=new HashSet<(string,string)>();
            return Check((owner,name));

            bool Check((string Schema,string Name) item){
                if(!visited.Add(item)){return false;}
                var function=writer.source.Function(item.Schema,item.Name)??throw Refused("呼び出す関数 "+item.Schema+"."+item.Name+" を、書き出しません。");
                var other=new MySqlWriter(writer.source);
                return Regex.IsMatch(string.Concat(other.Scalar(function)),@"\b(?:FROM|JOIN)[ (]+`",RegexOptions.CultureInvariant)||other.called.Any(Check);
            }
        }
        private (string Sql,SqlTypeDescriptor Type) Inner(Expression select){
            if(IsChangedName(select.Source!)){throw CountsRows();}
            var row=this.Open(select.Source!);
            if(this.target is{} updated&&(row.Schema,row.Table.Name)==(updated.Schema,updated.Table.Name)&&row.Origin==Origin.Table){throw Refused("書き換える表 "+row.Table.Name+" を、同じ文の内側の問い合わせで読んでいます。");}
            if(row.Origin==Origin.Table){this.ReadRows(row);}
            this.scopes.Add([row]);
            try{
                Expression[] conditions=[..select.Operands!.Skip(1).SelectMany(Parts)];
                if(row.Origin==Origin.Own){
                    // 変わった行と同じ組の行だけを読むなら、その組の最後の行で動いたときに、全部がそろっている。
                    if(this.group is not{} links||!links.All(link=>this.Equalities(conditions).Any(pair=>pair.Left==(row,link.Key)&&pair.Right==(this.target,link.Column)))){throw ReadsOwn();}
                    if(action==TriggerActionType.Update){this.kept.UnionWith(links.Select(static link=>link.Key));}
                }
                var value=this.Scalar(select.Operands![0]);
                var type=writer.types.Of(value)??throw Refused("内側の問い合わせの値の型が決まりません。");
                if(select.Distinct&&(SqlTypeRules.IsString(type)||SqlTypeRules.IsBinary(type))){throw Refused("文字の重複を除く内側の問い合わせは、トリガーの中ではまだ書けません。");}
                return("SELECT "+(select.Distinct?"DISTINCT ":"")+writer.Expression(value)+" FROM "+writer.Relation(row.Schema,row.Table.Name)+writer.As(row.Alias)+this.Where(conditions),type);
            }finally{this.scopes.RemoveAt(this.scopes.Count-1);}
        }
        private NativeExpression Condition(Expression expression){
            static NativeBinaryExpression Both(string operation,NativeExpression left,NativeExpression right)=>new(operation,left,right){UsesSqlNullSemantics=true};
            switch(expression){
                case{Kind:ExpressionKind.And or ExpressionKind.Or,Operands:[var left,var right]}:return Both(expression.Kind==ExpressionKind.And?"&&":"||",this.Condition(left),this.Condition(right));
                case{Kind:ExpressionKind.Not,Operands:[var operand]}:return new NativeUnaryExpression("!",this.Condition(operand));
                case{Kind:ExpressionKind.Compare,Operands:[var left,var right]}:
                    return Both(expression.Comparison switch{
                        BooleanComparisonType.Equals=>"==",BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation=>"!=",
                        BooleanComparisonType.LessThan=>"<",BooleanComparisonType.LessThanOrEqualTo=>"<=",
                        BooleanComparisonType.GreaterThan=>">",BooleanComparisonType.GreaterThanOrEqualTo=>">=",
                        _=>throw Refused("この比較は、まだ書けません。 "+expression.Comparison)
                    },this.Scalar(left),this.Scalar(right));
                case{Kind:ExpressionKind.Between or ExpressionKind.NotBetween,Operands:[var value,var from,var to]}:{
                    var range=Both("&&",Both(">=",this.Scalar(value),this.Scalar(from)),Both("<=",this.Scalar(value),this.Scalar(to)));
                    return expression.Kind==ExpressionKind.Between?range:new NativeUnaryExpression("!",range);
                }
                case{Kind:ExpressionKind.IsNull or ExpressionKind.IsNotNull,Operands:[var operand]}:{
                    var missing=new NativeSqlOperator("IsNull",[this.Scalar(operand)]);
                    return expression.Kind==ExpressionKind.IsNull?missing:new NativeUnaryExpression("!",missing);
                }
                case{Kind:ExpressionKind.ColumnUpdated}:return this.Written(ReferenceEquals(this.Reduce(expression),always)?"(1=1)":"(1=0)",NativeExpressionTypes.Condition);
                case{Kind:ExpressionKind.InSubquery,Operands:[var value,var select]}:{
                    if(IsChangedName(select.Source!)){throw Refused("変わった行の全部の中にあるかを、IN で調べています。MySQL のトリガーからは、いま動いている1行しか見えません。");}
                    var left=this.Scalar(value);
                    var type=writer.types.Of(left)??throw Refused("比べる値の型が決まりません。");
                    var (text,other)=this.Inner(select);
                    if(SqlTypeRules.IsString(type)||SqlTypeRules.IsBinary(type)||Type(type)!=Type(other)&&!(SqlTypeRules.IsInteger(type)&&SqlTypeRules.IsInteger(other))){
                        throw Refused("IN の内側の問い合わせは、トリガーの中では、同じ型の数・日付・GUID どうしだけを書けます。 "+type+","+other);
                    }
                    return this.Written("("+writer.Expression(left)+" IN ("+text+"))",NativeExpressionTypes.Condition);
                }
                default:throw Refused("トリガーの中のこの条件は、まだ書けません。 "+expression.Kind);
            }
        }
    }
}
