using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Seamless.Database.Rdbms;

namespace Seamless.Database.Compilation;

public sealed partial class VendorSqlGenerator{
    // 値を変換できる SQL Server の型。
    private static readonly Regex ConversionType=new(@"\A(int|bigint|smallint|tinyint|bit|float|real|date|datetime|smalldatetime|money|smallmoney|uniqueidentifier|xml|sql_variant|hierarchyid|geometry|geography|time|datetimeoffset|(?:time|datetime2|datetimeoffset)\([0-7]\)|(?:decimal|numeric)\([1-9][0-9]?,[0-9]{1,2}\)|(?:nvarchar|varchar|varbinary)\(max\)|(?:nvarchar|varchar|nchar|char|varbinary|binary)\([1-9][0-9]{0,3}\))\z",RegexOptions.CultureInvariant);
    private sealed partial class Dialect{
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
        private string StatementText(NativeScalarStatement statement){
            switch(statement){
                case NativeProcedureDeclare declaration:return $"DECLARE @{declaration.Name} {declaration.SqlType}";
                case NativeScalarSet assignment:return $"SET @{assignment.Name}={this.Expression(assignment.Value)}";
                case NativeProcedureOption option:
                    return "SET "+(option.Setting switch{NativeProcedureSetting.SuppressRowCount=>"NOCOUNT",_=>"XACT_ABORT"})+(option.On?" ON":" OFF");
                case NativeProcedureLoopExit exit:return exit.Continues?"CONTINUE":"BREAK";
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
                case NativeProcedureResult result:{
                    var names=result.Columns.Select(static column=>column.Name).ToArray();
                    var (items,from)=this.Rows(result.Rows,names);
                    return "SELECT "+Top(result.Rows)+string.Join(",",names.Select((name,index)=>name.Length==0?items[index]:items[index]+" AS "+this.Quote(name)))+from;
                }
                case NativeProcedureAssignment assignment:{
                    var (items,from)=this.Rows(assignment.Rows,[]);
                    return "SELECT "+Top(assignment.Rows)+string.Join(",",assignment.Targets.Select((target,index)=>"@"+target+"="+items[index]))+from;
                }
                case NativeProcedureInsertRows insert:{
                    var target="INSERT INTO "+this.Relation(insert.Schema,insert.Table)+" ("+this.ColumnList(insert.Columns)+")";
                    if(insert.Rows is null){
                        return target+" VALUES "+string.Join(",",insert.Values.Select(row=>"("+string.Join(",",row.Values.Select(value=>this.Expression(value)))+")"));
                    }
                    var (items,from)=this.Rows(insert.Rows,[]);
                    return target+" SELECT "+string.Join(",",items)+from;
                }
                case NativeProcedureUpdate update:{
                    // 変数へ入れる値も、列へ入れる値も、更新前の行から決まる。並べる順番は結果に関わらない。
                    var assignments=" SET "+string.Join(",",[..update.Reads.Select(read=>"@"+read.Name+"="+this.Expression(read.Value)),
                        ..update.Columns.Select((column,index)=>this.Quote(column)+"="+this.Expression(update.Values[index]))]);
                    if(update.Output is{} output){assignments+=this.Output(output,update);}
                    var where=this.Where(update.Predicate);
                    var table=this.Relation(update.Schema,update.Table);
                    // 副問い合わせが外側の行を見るときだけ、書き込み先に名前を付ける。
                    return this.ReadsOuterRow(assignments+where)?$"UPDATE q{assignments} FROM {table} AS q{where}":$"UPDATE {table}{assignments}{where}";
                }
                case NativeProcedureDelete delete:{
                    var where=this.Where(delete.Predicate);
                    var table=this.Relation(delete.Schema,delete.Table);
                    return this.ReadsOuterRow(where)?$"DELETE FROM q FROM {table} AS q{where}":$"DELETE FROM {table}{where}";
                }
                case NativeProcedureCall call:{
                    var arguments=string.Join(",",call.Arguments.Select(argument=>(argument.Name is null?"":argument.Name+"=")+this.Expression(argument.Value)+(argument.IsOutput?" OUTPUT":"")));
                    return "EXECUTE "+(call.Status is null?"":"@"+call.Status+"=")+this.Relation(call.Schema,call.Name)+(arguments.Length==0?"":" "+arguments);
                }
                default:throw new NotSupportedException("手続きの文を SQL Server の文へ変換できません。");
            }

            static string Top(NativeProcedureRows rows)=>rows.Top is{} count?"TOP ("+count.ToString(CultureInfo.InvariantCulture)+") ":"";
        }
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
        private bool ReadsOuterRow(string sql)=>sql.Contains("q.[",StringComparison.Ordinal);
        private string Where(NativeExpression? predicate)=>predicate is null?"":" WHERE "+this.Expression(predicate);
        // 行ごとの値と、その行を読む FROM・WHERE・ORDER BY。names は結果の列の名前で、代入や書き込みでは空。
        private (string[] Items,string From) Rows(NativeProcedureRows rows,string[] names){
            var source=rows.Source;
            var enclosing=this.appliedColumns;
            try{
                var filters=new List<string>();
                string from;
                if(this.Joined(source,filters) is{} joined){
                    from=" FROM "+joined;
                }else{
                    this.appliedColumns=null;
                    filters.Clear();
                    from=" FROM ("+this.Query(source)+") AS q";
                    if(source.SystemTimeAsOf is null&&source.RecursiveCte is null&&source.RecursiveSourceColumns.IsDefault&&source.Stages.All(static stage=>stage is NativeFilter)){
                        var predicates=source.Stages.OfType<NativeFilter>().Select(filter=>this.Expression(filter.Predicate)).ToArray();
                        // 表を読まない SELECT は、値が仮の行を見ていなければ、FROM が要らない。
                        if(source.Table is not null||source.Singleton.HasValue&&!rows.Items.Select(item=>this.Expression(item)).Concat(predicates)
                            .Any(static text=>Regex.IsMatch(text,@"(?<!AS )\[Value\]",RegexOptions.CultureInvariant))){
                            from=source.Table is{} table?" FROM "+this.Relation(table.Schema,table.Name)+" AS q":"";
                            filters.AddRange(predicates);
                        }
                    }
                }
                var items=rows.Items.Select(item=>this.Expression(item)).ToArray();
                if(filters.Count!=0){from+=" WHERE "+string.Join(" AND ",filters);}
                if(rows.Order.IsEmpty){return(items,from);}
                return(items,from+" ORDER BY "+string.Join(",",rows.Order.Select(key=>Key(key.Column)+(key.Descending?" DESC":""))));

                // 列の名前だけを書くと、同じ名前の結果の列の方で並ぶ。結果の列は結果の名前で、ほかは表の別名を付けて書く。
                string Key(int index)=>index>=names.Length?this.Expression(rows.Items[index],this.appliedColumns is null?"q":null)
                    :names[index].Length!=0&&names.Count(name=>name.Equals(names[index],StringComparison.OrdinalIgnoreCase))==1?this.Quote(names[index])
                    :(index+1).ToString(CultureInfo.InvariantCulture);
            }finally{this.appliedColumns=enclosing;}
        }

        /// <summary>表の結合を、入れ子にせずに書く。列の書き方は <see cref="appliedColumns"/> に入れる。この形で書けなければ null。</summary>
        private string? Joined(NativeQuery source,List<string> filters){
            var start=source.Stages.Length;
            while(start>0&&source.Stages[start-1] is NativeFilter or NativeJoin){start--;}
            if(!source.Stages.Skip(start).Any(static stage=>stage is NativeJoin)){return null;}
            var tables=0;
            if(Leaf(source with{Stages=source.Stages[..start]}) is not{} first){return null;}
            var (text,columns)=first;
            foreach(var stage in source.Stages.Skip(start)){
                this.appliedColumns=columns;
                if(stage is not NativeJoin join){
                    filters.Add(this.Expression(((NativeFilter)stage).Predicate));
                    continue;
                }
                var lefts=join.Keys.Select(key=>this.Expression(key.Left)).ToArray();
                var end=join.Right.Stages.Length;
                while(end>0&&join.Right.Stages[end-1] is NativeFilter){end--;}
                if(Leaf(join.Right with{Stages=join.Right.Stages[..end]}) is not{} right){return null;}
                this.appliedColumns=right.Columns;
                var conditions=join.Keys.Select((key,index)=>lefts[index]+" = "+this.Expression(key.Right)).ToList();
                // 外部結合では、右側の絞り込みを WHERE に出すと、相手の無い行まで消える。
                (join.IsLeft?conditions:filters).AddRange(join.Right.Stages.Skip(end).Cast<NativeFilter>().Select(filter=>this.Expression(filter.Predicate)));
                if(join.On is{} extra){
                    this.appliedColumns=Paired(columns,right.Columns);
                    conditions.Add(this.Expression(extra));
                }
                if(join.IsLeft&&conditions.Count==0){return null;}
                text+=(join.IsLeft?" LEFT JOIN ":conditions.Count==0?" CROSS JOIN ":" INNER JOIN ")+right.Text+(conditions.Count==0?"":" ON "+string.Join(" AND ",conditions));
                columns=Paired(columns,right.Columns);
            }
            this.appliedColumns=columns;
            return text;

            static Dictionary<string,string> Paired(Dictionary<string,string> first,Dictionary<string,string> second)=>first.Select(static pair=>KeyValuePair.Create("Item1."+pair.Key,pair.Value))
                .Concat(second.Select(static pair=>KeyValuePair.Create("Item2."+pair.Key,pair.Value))).ToDictionary(StringComparer.Ordinal);

            (string Text,Dictionary<string,string> Columns)? Leaf(NativeQuery query){
                if(query.RecursiveCte is not null||!query.RecursiveSourceColumns.IsDefault||query.VisibleResultColumns is not null||query.Stages.Any(static stage=>stage is NativeOrder)){return null;}
                this.appliedColumns=null;
                var alias=this.RowAlias("t"+(++tables).ToString(CultureInfo.InvariantCulture)+(this.outerRows.Count==0?"":"_"));
                string text;
                IEnumerable<string> names;
                if(query is{Table:{} table,SystemTimeAsOf:null,Stages.IsEmpty:true}){(text,names)=(this.Relation(table.Schema,table.Name),table.Columns.Select(static column=>column.Name));}
                else{
                    text="("+this.Query(query,out var read)+")";
                    names=read;
                }
                return(text+" AS "+alias,names.ToDictionary(static name=>name,name=>alias+"."+this.Quote(name),StringComparer.Ordinal));
            }
        }

        private string StatementOperator(NativeSqlOperator expression,string[] args){
            switch(expression.Operator){
                case "Function" when expression.Operands[0] is NativeConstantExpression{Value:string name}&&Regex.IsMatch(name,@"\A[A-Z][A-Z0-9_]*\z",RegexOptions.CultureInvariant):
                    // 取り除く文字を指定した TRIM だけは、書き方が違う。
                    return name=="TRIM"&&args.Length==3?"TRIM("+args[2]+" FROM "+args[1]+")":name+"("+string.Join(",",args.Skip(1))+")";
                case "Keyword" when expression.Operands is [NativeConstantExpression{Value:string word}]&&Regex.IsMatch(word,@"\A[a-z_]+\z",RegexOptions.CultureInvariant):return word;
                case "GlobalVariable" when expression.Operands is [NativeConstantExpression{Value:"TRANCOUNT" or "ROWCOUNT" or "ERROR" or "IDENTITY"} variable]:return "@@"+variable.Value;
                case "DecimalLiteral" when expression.Operands is [NativeConstantExpression{Value:decimal}]:return args[0]+".";
                case "BinaryLiteral" when expression.Operands is [NativeConstantExpression{Value:string bytes}]&&Regex.IsMatch(bytes,@"\A([0-9A-Fa-f]{2})*\z",RegexOptions.CultureInvariant):return "0x"+bytes;
                case "Modulo" when args.Length==2:return "("+Signed(args[0])+"%"+args[1]+")";
                case "InQuery" when expression.Operands is [_,NativeScalarQuery]:return "("+args[0]+" IN "+args[1]+")";
                default:throw new NotSupportedException("SQL Server の演算を復元できません。 "+expression.Operator);
            }
        }
    }
}
