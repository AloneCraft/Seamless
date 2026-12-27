using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Seamless.Database.SqlServer;

internal sealed partial class SqlServerWriter{
    // 値を変換できる SQL Server の型。
    private static readonly Regex ConversionType=new(@"\A(int|bigint|smallint|tinyint|bit|float|real|date|datetime|smalldatetime|money|smallmoney|uniqueidentifier|xml|sql_variant|hierarchyid|geometry|geography|time|datetimeoffset|(?:time|datetime2|datetimeoffset)\([0-7]\)|(?:decimal|numeric)\([1-9][0-9]?,[0-9]{1,2}\)|(?:nvarchar|varchar|varbinary)\(max\)|(?:nvarchar|varchar|nchar|char|varbinary|binary)\([1-9][0-9]{0,3}\))\z",RegexOptions.CultureInvariant);
    // 表の形の引数の型。
    private static readonly Regex TableParameterType=new(@"\A\[(?:[^\]]|\]\])+\]\.\[(?:[^\]]|\]\])+\] READONLY\z",RegexOptions.CultureInvariant);
    // 行番号を残す文があるときは、改行の位置を元の行に合わせる。
    private sealed class ProcedureText{
        private readonly List<(string Text,int Indent,int? Line,bool Statement)> parts=[];
        private int? next;
        private int empty;
        internal int Indent{get;set;}
        internal void Position(int line)=>this.next=line;
        // statement は、文の始まり。改行が足りないときは、文の始まりの前を優先して改行する。
        internal void Add(string text,bool statement=true){
            this.parts.Add((text,this.Indent,this.next,statement));
            this.next=null;
        }
        // SQL の BEGIN と END の間には、文が1つは要る。何も変えない宣言を置く。
        internal string NoOperation=>$"DECLARE @__empty{(++this.empty).ToString(CultureInfo.InvariantCulture)} bit;";
        public override string ToString(){
            var text=new StringBuilder(this.parts[0].Text);
            var current=1+Breaks(this.parts[0].Text);
            for(var start=1;start<this.parts.Count;){
                // 行の決まった次の部分までを、ひとまとまりで並べる。
                var end=this.parts.FindIndex(start,static part=>part.Line is not null);
                var last=end<0?this.parts.Count-1:end;
                var room=end<0?int.MaxValue:this.parts[end].Line!.Value-current-Enumerable.Range(start,end-start).Sum(index=>Breaks(this.parts[index].Text));
                if(room<0){throw new NotSupportedException("元の文の行番号に合わせて書けません。 "+this.parts[end].Line!.Value.ToString(CultureInfo.InvariantCulture));}
                var broken=Enumerable.Range(start,last-start+(end<0?1:0)).OrderByDescending(index=>this.parts[index].Statement).ThenBy(index=>this.parts[index].Indent).Take(room).ToHashSet();
                for(var index=start;index<=last;index++){
                    var (part,indent,line,_)=this.parts[index];
                    var breaks=line is{} target?target-current:broken.Contains(index)?1:0;
                    if(breaks==0){text.Append(' ');}
                    else{text.Append('\n',breaks).Append(' ',indent*4);}
                    text.Append(part);
                    current+=breaks+Breaks(part);
                }
                start=last+1;
            }
            return text.ToString();
        }
        private static int Breaks(string text)=>text.Count(static character=>character=='\n');
    }
    private string StatementProcedure(NativeQueryDefinition definition){
        var text=new ProcedureText();
        var parameters=string.Join(",",definition.Parameters.Select(this.ProcedureParameter));
        text.Add("CREATE PROCEDURE "+this.Relation(definition.Schema,definition.Name)+(parameters.Length==0?"":" "+parameters)
            +(definition.ExecuteAsOwner?" WITH EXECUTE AS OWNER":"")+" AS");
        text.Add("BEGIN");
        this.Block(text,definition.ProcedureStatements);
        text.Add("END;");
        return text.ToString();
    }
    private void Block(ProcedureText text,ImmutableArray<NativeScalarStatement> statements){
        text.Indent++;
        if(!statements.Any(static statement=>statement is not NativeProcedurePosition)){text.Add(text.NoOperation);}
        foreach(var statement in statements){this.Statement(text,statement);}
        text.Indent--;
    }
    private void Statement(ProcedureText text,NativeScalarStatement statement){
        switch(statement){
            case NativeProcedurePosition position:text.Position(position.Line);return;
            case NativeScalarIf{Condition:NativeSqlOperator{Operator:NativeProcedureLocal.Reads}}:return;
            case NativeProcedureLocal{Statement:NativeProcedureCursorOpen} local:this.Statement(text,local.Statement);return;
            case NativeProcedureWith with:text.Add(this.RecursiveDefinition(with.Definition));return;
            case NativeProcedureCursorOpen open:{
                var name=this.Quote(open.Name);
                var again=open.Renewed?$"IF CURSOR_STATUS(N'local',{this.Literal(open.Name)})>-3 DEALLOCATE {name}; ":"";
                var (items,from)=this.Rows(open.Rows,[]);
                var recursive=open.Rows.Source.RecursiveCte;
                // 行を読むのは OPEN の時。エラーの行番号が変わらないように、宣言と同じ行に書く。
                text.Add($"{again}DECLARE {name} CURSOR LOCAL STATIC FORWARD_ONLY READ_ONLY FOR {(recursive is null?"":this.RecursiveDefinition(recursive)+" ")}SELECT "
                    +Top(open.Rows)+string.Join(",",items.Take(open.Columns))+from+(recursive is null?"":Limit(recursive))+$"; OPEN {name};");
                return;
            }
            case NativeProcedureCursorFetch fetch:
                text.Add($"FETCH NEXT FROM {this.Quote(fetch.Name)} INTO {string.Join(",",fetch.Targets.Select(static target=>"@"+target))};");
                text.Add("IF @@FETCH_STATUS<>0 BREAK;");
                return;
            case NativeProcedureCursorClose close:
                text.Add($"CLOSE {this.Quote(close.Name)};");
                text.Add($"DEALLOCATE {this.Quote(close.Name)};");
                return;
            case NativeScalarIf branch:
                text.Add("IF "+this.Expression(branch.Condition));
                text.Add("BEGIN",statement:false);
                this.Block(text,branch.WhenTrue);
                if(!branch.WhenFalse.IsEmpty){
                    text.Add("END ELSE BEGIN",statement:false);
                    this.Block(text,branch.WhenFalse);
                }
                text.Add("END;",statement:false);
                return;
            case NativeProcedureWhile loop:
                text.Add("WHILE "+this.Expression(loop.Condition));
                text.Add("BEGIN",statement:false);
                this.Block(text,loop.Body);
                text.Add("END;",statement:false);
                return;
            case NativeProcedureCatch guarded:
                text.Add("BEGIN TRY");
                this.Block(text,guarded.Body);
                text.Add("END TRY",statement:false);
                text.Add("BEGIN CATCH");
                this.Block(text,guarded.Handler);
                text.Add("END CATCH;",statement:false);
                return;
            default:text.Add(this.StatementText(statement)+";");return;
        }
    }
    private string WorkTableText(NativeProcedureWorkTable table,NativeProcedureNumberedWorkTable? numbered){
        var parts=this.TableParts(table.Columns,table.Keys,numbered).Concat(table.Broken.Select(broken=>$"CHECK (NOT ({this.Expression(broken)}))"));
        return (table.Name.StartsWith('@')?$"DECLARE {this.Relation("",table.Name)} TABLE":$"CREATE TABLE {this.Relation("",table.Name)}")+$" ({string.Join(",",parts)})";
    }
    private IEnumerable<string> TableParts(ImmutableArray<NativeProcedureWorkColumn> columns,ImmutableArray<NativeProcedureWorkKey> keys,NativeProcedureNumberedWorkTable? numbered){
        foreach(var column in columns.Where(column=>column.Collation is not null&&keys.Any(key=>key.Columns.Contains(column.Name)))){RequirePadded(column.Collation!);}
        return columns.Select(column=>$"{this.Quote(column.Name)} {column.SqlType}{(numbered?.Column==column.Name?string.Create(CultureInfo.InvariantCulture,$" IDENTITY({numbered.Start},{numbered.Step})"):"")}{(column.Collation is null?"":" COLLATE "+(Regex.IsMatch(column.Collation,@"\A[A-Za-z0-9_]+\z",RegexOptions.CultureInvariant)?SqlServerSchemaScript.CollationName(column.Collation):throw new NotSupportedException("照合順序の名前を書けません。 "+column.Collation)))}{(column.IsNullable?" NULL":" NOT NULL")}")
            .Concat(keys.Select(key=>$"UNIQUE ({this.ColumnList(key.Columns)})"));
    }
    private string StatementText(NativeScalarStatement statement){
        switch(statement){
            case NativeProcedureLocal local:return this.StatementText(local.Statement);
            case NativeProcedureWorkTable table:return this.WorkTableText(table,null);
            case NativeProcedureNumberedWorkTable numbered:return this.WorkTableText(numbered.Table,numbered);
            case NativeProcedureTypedWorkTable typed:
                this.Use(typed.Type);
                return $"DECLARE {this.Relation("",typed.Name)} {typed.Type.SqlName}";
            case NativeProcedureTruncate truncate:return "TRUNCATE TABLE "+this.Relation(truncate.Schema,truncate.Table);
            case NativeProcedureExplicitNumbers numbers:return $"SET IDENTITY_INSERT {this.Relation(numbers.Schema,numbers.Table)} {(numbers.Allow?"ON":"OFF")}";
            case NativeProcedureDeclare declaration:return $"DECLARE @{declaration.Name} {declaration.SqlType}";
            case NativeScalarSet assignment:return $"SET @{assignment.Name}={this.Expression(assignment.Value)}";
            case NativeProcedureOption option:
                return "SET "+(option.Setting switch{NativeProcedureSetting.SuppressRowCount=>"NOCOUNT",_=>"XACT_ABORT"})+(option.On?" ON":" OFF");
            case NativeProcedureLoopExit exit:return exit.Continues?"CONTINUE":"BREAK";
            case NativeScalarReturn exit:return "RETURN "+this.Expression(exit.Value);
            case NativeProcedureExit exit:return exit.Value is{} value?"RETURN "+this.Expression(value):"RETURN";
            case NativeProcedurePrint print:return "PRINT "+this.Expression(print.Value);
            case NativeProcedureTransaction transaction:
                return transaction.Action switch{
                    NativeTransactionAction.Begin=>"BEGIN TRANSACTION",
                    NativeTransactionAction.Commit=>"COMMIT TRANSACTION",
                    NativeTransactionAction.Rollback=>"ROLLBACK TRANSACTION",
                    NativeTransactionAction.Save=>"SAVE TRANSACTION "+this.Quote(transaction.Savepoint!),
                    _=>"ROLLBACK TRANSACTION "+this.Quote(transaction.Savepoint!)
                };
            case NativeProcedureThrow{Number:null}:return "THROW";
            case NativeProcedureThrow error:return $"THROW {this.Expression(error.Number!)},{this.Expression(error.Message!)},{this.Expression(error.State!)}";
            case NativeProcedureRaise raise:
                return "RAISERROR("+string.Join(",",new[]{raise.Message,raise.Severity,raise.State}.Concat(raise.Arguments).Select(value=>this.Expression(value)))+")";
            // WITH は、前の NativeProcedureWith が書く。
            case NativeProcedureResult{Rows.Source.RecursiveCte:{} recursive} result:
                return this.StatementText(result with{Rows=Repeated(result.Rows)})+Limit(recursive);
            case NativeProcedureAssignment{Rows.Source.RecursiveCte:{} recursive} assignment:
                return this.StatementText(assignment with{Rows=Repeated(assignment.Rows)})+Limit(recursive);
            case NativeProcedureInsertRows{Rows:{Source.RecursiveCte:{} recursive} rows} insert:
                return this.StatementText(insert with{Rows=Repeated(rows)})+Limit(recursive);
            case NativeProcedureResult result:{
                var names=result.Columns.Select(static column=>column.Name).ToArray();
                var (items,from)=this.Rows(result.Rows,names);
                return "SELECT "+Top(result.Rows)+string.Join(",",names.Select((name,index)=>name.Length==0?items[index]:items[index]+" AS "+this.Quote(name)))+from;
            }
            case NativeProcedureAssignment assignment:{
                var (items,from)=this.Rows(assignment.Rows,[]);
                return "SELECT "+Top(assignment.Rows)+string.Join(",",assignment.Targets.Select((target,index)=>"@"+target+"="+items[index]))+from;
            }
            case NativeProcedureInsertRows{Columns.IsEmpty:true} insert:return $"INSERT INTO {this.Relation(insert.Schema,insert.Table)} DEFAULT VALUES";
            case NativeProcedureInsertRows insert:{
                var target="INSERT INTO "+this.Relation(insert.Schema,insert.Table)+" ("+this.ColumnList(insert.Columns)+")";
                if(insert.Rows is null){
                    return target+" VALUES "+string.Join(",",insert.Values.Select(row=>"("+string.Join(",",row.Values.Select(value=>this.Expression(value)))+")"));
                }
                var (items,from)=this.Rows(insert.Rows,[]);
                return target+" SELECT "+Top(insert.Rows)+string.Join(",",items.Take(insert.Columns.Length))+from;
            }
            case NativeProcedureUpdate update:{
                // 変数へ入れる値も、列へ入れる値も、更新前の行から決まる。並べる順番は結果に関わらない。
                var assignments=" SET "+string.Join(",",[..update.Reads.Select(read=>"@"+read.Name+"="+this.Expression(read.Value)),
                    ..update.Columns.Select((column,index)=>this.Quote(column)+"="+this.Expression(update.Values[index]))]);
                if(update.Output is{} output){assignments+=this.Output(output,update);}
                var where=this.Where(update.Predicate);
                var table=this.Relation(update.Schema,update.Table);
                // 副問い合わせが外側の行を見るときだけ、書き込み先に名前を付ける。
                return this.ReadsRow(assignments+where,"q")?$"UPDATE q{assignments} FROM {table} AS q{where}":$"UPDATE {table}{assignments}{where}";
            }
            case NativeProcedureDelete delete:{
                var where=this.Where(delete.Predicate);
                var table=this.Relation(delete.Schema,delete.Table);
                return this.ReadsRow(where,"q")?$"DELETE FROM q FROM {table} AS q{where}":$"DELETE FROM {table}{where}";
            }
            case NativeProcedureMerge merge:{
                // SQL Server は、同じ場合の同じ動きを2回書けない。条件の無い決まりの後にも、同じ場合の決まりを書けない。
                if(merge.Rules.GroupBy(static rule=>(rule.Row,rule.Item)).Any(static group=>group.GroupBy(static rule=>rule.Action).Any(static same=>same.Skip(1).Any())||group.SkipLast(1).Any(static rule=>rule.Test is null))){
                    throw new NotSupportedException("SQL Server の MERGE は、同じ場合の UPDATE、DELETE、INSERT を1回ずつしか書けません。条件の無い決まりは、その場合の最後に1つだけ書けます。 "+merge.Table);
                }
                // 書く表は q、相手は s。副問い合わせの中の表の名前とは重ならない。
                var source=merge.Source is{Table:{} table,Stages.IsEmpty:true}?this.Relation(table.Schema,table.Name):$"({this.Query(merge.Source)})";
                var text=new StringBuilder($"MERGE {this.Relation(merge.Schema,merge.Table)} AS q USING {source} AS s ON {this.Expression(merge.On,"q")}");
                foreach(var rule in merge.Rules){
                    var values=rule.Values.Select(value=>this.Expression(value,"q")).ToArray();
                    text.Append(rule switch{{Row:false}=>" WHEN NOT MATCHED",{Item:false}=>" WHEN NOT MATCHED BY SOURCE",_=>" WHEN MATCHED"});
                    if(rule.Test is{} test){text.Append(" AND "+this.Expression(test,"q"));}
                    text.Append(rule.Action switch{
                        "Update"=>" THEN UPDATE SET "+string.Join(",",rule.Columns.Select((column,index)=>this.Quote(column)+"="+values[index])),
                        "Insert" when rule.Columns.IsEmpty=>" THEN INSERT DEFAULT VALUES",
                        "Insert"=>$" THEN INSERT ({this.ColumnList(rule.Columns)}) VALUES ({string.Join(",",values)})",
                        _=>" THEN DELETE"
                    });
                }
                return text.ToString();
            }
            case NativeProcedureCall call:{
                if(call.Arguments.Any(static argument=>argument.Value is not(NativeParameterExpression or NativeConstantExpression or NativeSqlOperator{Operator:"GlobalVariable" or "DecimalLiteral"}))){
                    throw new NotSupportedException("SQL Server の手続きの呼び出しは、計算した値を直接渡せません。先に変数へ入れてください。 "+call.Name);
                }
                var arguments=string.Join(",",call.Arguments.Select(argument=>(argument.Name is null?"":argument.Name+"=")+this.Expression(argument.Value)+(argument.IsOutput?" OUTPUT":"")));
                return "EXECUTE "+(call.Status is null?"":"@"+call.Status+"=")+this.Relation(call.Schema,call.Name)+(arguments.Length==0?"":" "+arguments);
            }
            default:throw new NotSupportedException("手続きの文を SQL Server の文へ変換できません。");
        }

        static NativeProcedureRows Repeated(NativeProcedureRows rows)=>rows with{Source=rows.Source with{RecursiveCte=null}};
    }
    private static string Limit(NativeRecursiveCte recursive)=>" OPTION (MAXRECURSION "+recursive.MaxRecursion.ToString(CultureInfo.InvariantCulture)+")";
    private static string Top(NativeProcedureRows rows)=>rows.Top is{} count?"TOP ("+count.ToString(CultureInfo.InvariantCulture)+") ":"";
    // 列へ入れる値と同じ式は、更新後の列として書く。ほかは、更新前の行の列から求める。
    private string Output(NativeProcedureInsertRows output,NativeProcedureUpdate update){
        const string before="deleted";
        var written=update.Values.Select(value=>this.Expression(value,before)).ToArray();
        var values=output.Values[0].Values.Select(value=>{
            var text=this.Expression(value,before);
            var index=value is NativeConstantExpression or NativeParameterExpression?-1:Array.IndexOf(written,text);
            if(index>=0){return "inserted."+this.Quote(update.Columns[index]);}
            return text.Contains("SELECT ",StringComparison.Ordinal)?throw new NotSupportedException("OUTPUT の中の副問い合わせは SQL Server の文へ変換できません。"):text;
        });
        return " OUTPUT "+string.Join(",",values)+" INTO "+this.Relation(output.Schema,output.Table)+" ("+this.ColumnList(output.Columns)+")";
    }
    private string StatementOperator(NativeSqlOperator expression,string[] args){
        switch(expression.Operator){
            case "Function" when expression.Operands[0] is NativeConstantExpression{Value:string name}&&Regex.IsMatch(name,@"\A[A-Z][A-Z0-9_]*\z",RegexOptions.CultureInvariant):
                // 取り除く文字を指定した TRIM だけは、書き方が違う。
                return name=="TRIM"&&args.Length==3?"TRIM("+args[2]+" FROM "+args[1]+")":name+"("+string.Join(",",args.Skip(1))+")";
            case "Keyword" when expression.Operands is [NativeConstantExpression{Value:string word}]&&Regex.IsMatch(word,@"\A[a-z_]+\z",RegexOptions.CultureInvariant):return word;
            case "NextValue" when expression.Operands is [NativeConstantExpression{Value:string schema},NativeConstantExpression{Value:string sequence}]:
                return "NEXT VALUE FOR "+this.Relation(schema,sequence);
            case "GlobalVariable" when expression.Operands is [NativeConstantExpression{Value:"TRANCOUNT" or "ROWCOUNT" or "ERROR" or "IDENTITY"} variable]:return "@@"+variable.Value;
            case "DecimalLiteral" when expression.Operands is [NativeConstantExpression{Value:decimal}]:return args[0]+".";
            case "BinaryLiteral" when expression.Operands is [NativeConstantExpression{Value:string bytes}]&&Regex.IsMatch(bytes,@"\A([0-9A-Fa-f]{2})*\z",RegexOptions.CultureInvariant):return "0x"+bytes;
            case "Modulo" when args.Length==2:return "("+Signed(args[0])+"%"+args[1]+")";
            case NativeProcedureMerge.Item when expression.Operands is [NativeConstantExpression{Value:string column}]:return "s."+this.Quote(column);
            case "InQuery" when expression.Operands is [var sought,NativeScalarQuery]&&this.Keeps(sought):throw NotPadded("比べる");
            case "InQuery" when expression.Operands is [_,NativeScalarQuery]:return "("+args[0]+" IN "+args[1]+")";
            default:throw new NotSupportedException("SQL Server の演算を復元できません。 "+expression.Operator);
        }
    }
}
