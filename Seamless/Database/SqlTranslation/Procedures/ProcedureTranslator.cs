using System.Globalization;
using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
namespace Seamless.Database.SqlTranslation;

/// <summary>1つの手続きを訳した結果。</summary>
/// <param name="Parameters">C# の引数。読み取り口と窓口を除く。</param>
/// <param name="Body">波かっこで囲んだ本体。</param>
/// <param name="RunsAsOwner">所有者の権限で動く手続きか。</param>
internal sealed record TranslatedProcedure(string Parameters,string Body,bool RunsAsOwner){
    /// <summary>手続きの中だけの表と、表の型の、1行の型。Owner は、宣言を置くクラス。表の型の物は、表の型のスキーマのクラスに置く。</summary>
    internal IReadOnlyList<(ProcedureClass Owner,string Name,string Text)> RowTypes{get;init;}=[];
}

/// <summary>C# と SQL Server で、手続きの動きが変わる所。取り込みと書き出しの下見で知らせる。</summary>
/// <param name="StopsOnError">SQL Server ではエラーの後も次の文へ進むが、C# ではそこで止まるか。</param>
/// <param name="FailsOnComputationError">SQL Server では失敗した計算を NULL にして続けるが、C# ではエラーになるか。</param>
/// <param name="DroppedLockHints">結果に関わらないロックの指定があるか。C# には書かない。</param>
/// <param name="UnorderedCursor">並べ替えの無いカーソルがあるか。読む順番は、どちらでも決まっていない。</param>
internal sealed record ProcedureDifferences(bool StopsOnError,bool FailsOnComputationError,bool DroppedLockHints,bool UnorderedCursor);

/// <summary>
/// SQL Server の手続きを、文を1つずつ C# に訳す。取引・TRY・エラーの扱いは <see cref="IProcedureExecution"/> の呼び出しにし、
/// 式と問い合わせは <see cref="SqlBinder"/> と <see cref="CSharpEmitter"/> に任せる。
/// 元の SQL や型の記録は残さない。長さや桁のように動きを決めるものだけを、関数の呼び出しとして C# に書く。
/// </summary>
internal sealed partial class ProcedureTranslator{
    private const string Window="sql";
    private const string Variables="global::Seamless.Database.SqlServer.Functions.SqlVariable";
    private const int MaximumDepth=32;

    private sealed record Local(string Name,SqlTypeDescriptor Type);

    private readonly RoutineCatalog routine;
    private readonly TranslationCatalog catalog;
    private readonly SourceDatabase? database;
    private readonly ProcedureStatementBody procedure;
    private readonly IReadOnlyDictionary<string,string> parameterNames;
    private readonly Dictionary<string,Local> locals=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,BoundExpression> variables=new(StringComparer.OrdinalIgnoreCase);
    // T-SQL の変数は大文字と小文字を区別しないので、C# の名前も区別せずに重なりを避ける。
    private readonly HashSet<string> identifiers=new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> savepoints=new(StringComparer.OrdinalIgnoreCase);
    private readonly SqlBinder binder;
    private readonly CSharpEmitter emitter;
    private readonly BoundScope scope=new(null);
    private readonly StringBuilder code=new();
    private readonly StringBuilder hoisted=new();
    private readonly Usage usage=new();
    private readonly Dictionary<string,BoundExpression> state;
    private readonly bool observed;
    private readonly List<(string Parameter,string Local)> outputs=[];
    private string? transactionName;
    // いまの文の WITH にある、自分自身を使う名前と、その回数の上限。
    private NamedRecursion? recursion;
    private int maximumRecursion;
    private int indent=1;

    private ProcedureTranslator(RoutineCatalog routine,TranslationCatalog catalog,SourceDatabase? database,ProcedureStatementBody procedure,IReadOnlyDictionary<string,string> parameterNames,bool observed){
        this.routine=routine;
        this.observed=observed;
        this.catalog=catalog;
        this.database=database;
        this.procedure=procedure;
        this.parameterNames=parameterNames;
        this.identifiers.UnionWith(["q",Window,"error","caught"]);
        this.identifiers.UnionWith(parameterNames.Values.Select(static name=>name.TrimStart('@')));
        this.state=new(StringComparer.OrdinalIgnoreCase){
            ["ERROR_NUMBER"]=State("Error?.Number",SqlTypeRules.Int),
            ["ERROR_SEVERITY"]=State("Error?.Severity",SqlTypeRules.Int),
            ["ERROR_STATE"]=State("Error?.State",SqlTypeRules.Int),
            ["ERROR_LINE"]=State("Error?.Line",SqlTypeRules.Int),
            ["ERROR_PROCEDURE"]=State("Error?.Procedure",SqlTypeRules.NVarChar(128,catalog.DatabaseCollation)),
            ["ERROR_MESSAGE"]=State("Error?.Message",SqlTypeRules.NVarChar(4000,catalog.DatabaseCollation)),
            ["XACT_STATE"]=new BoundLiteral($"(short?){Window}.TransactionState",new("smallint")),
            ["USER_NAME"]=State("CurrentUser",SqlTypeRules.NVarChar(128,catalog.DatabaseCollation)),
            ["SCOPE_IDENTITY"]=State("ScopeIdentity",SqlTypeRules.Decimal(38,0)),
            ["@@IDENTITY"]=State("LastIdentity",SqlTypeRules.Decimal(38,0)),
            ["@@TRANCOUNT"]=new BoundLiteral($"(int?){Window}.TransactionCount",SqlTypeRules.Int),
            ["@@ROWCOUNT"]=new BoundLiteral($"(int?){Window}.LastRowCount",SqlTypeRules.Int),
            ["@@ERROR"]=new BoundLiteral($"(int?){Window}.LastErrorNumber",SqlTypeRules.Int)
        };
        this.binder=new(catalog,variables:this.variables,useDefaultSession:false,procedureFunctions:this.state){AllowTop=true,StatementSession=Clock,WorkTable=this.FindWorkTable,Sequence=this.NextNumber};
        this.emitter=new(){ReservedNames=this.identifiers,TextRules=catalog.TextRules};

        static BoundLiteral State(string member,SqlTypeDescriptor type)=>new(Window+"."+member,type);
    }

    /// <summary>
    /// 呼び出し元の CATCH がエラーの行番号を読みうる手続き(TRY の中から呼ばれるものと、そこからさらに呼ばれるもの)。
    /// 名前は大文字の (スキーマ,名前)。
    /// </summary>
    internal static HashSet<(string,string)> ObservedProcedures(DatabaseCatalog catalog){
        var calls=new Dictionary<(string,string),(HashSet<(string,string)> Protected,HashSet<(string,string)> All)>();
        foreach(var schema in catalog.Schemas){
            foreach(var routine in schema.Routines){
                if(routine.Kind!=RoutineKind.StoredProcedure||routine.Definition is not{} definition||!definition.Contains("EXEC",StringComparison.OrdinalIgnoreCase)){continue;}
                using var reader=new StringReader(definition);
                var script=new TSql180Parser(true).Parse(reader,out var errors);
                if(errors.Count!=0){continue;}
                var usage=new Usage{Schema=schema.Name};
                script.Accept(usage);
                if(!usage.ObservesLines){usage.ProtectedCalls.Clear();}
                calls[(schema.Name.ToUpperInvariant(),routine.Name.ToUpperInvariant())]=(usage.ProtectedCalls,usage.Calls);
            }
        }
        var observed=new HashSet<(string,string)>();
        var pending=new Stack<(string,string)>(calls.Values.SelectMany(static call=>call.Protected));
        while(pending.TryPop(out var name)){
            if(observed.Add(name)&&calls.TryGetValue(name,out var next)){foreach(var called in next.All){pending.Push(called);}}
        }
        return observed;
    }

    /// <summary>訳せたら結果を返す。訳せない形なら、理由を reason に入れて null を返す。</summary>
    internal static TranslatedProcedure? Translate(RoutineCatalog routine,TranslationCatalog catalog,SourceDatabase? database,IReadOnlyDictionary<string,string> parameterNames,bool observed,out string reason){
        reason="";
        using var reader=new StringReader(routine.Definition!);
        var script=new TSql180Parser(true).Parse(reader,out var errors);
        if(errors.Count!=0||script is not TSqlScript{Batches:[{Statements:[ProcedureStatementBody procedure]}]}){
            reason="手続きの定義を読み取れません。";
            return null;
        }
        try{
            return new ProcedureTranslator(routine,catalog,database,procedure,parameterNames,observed).Run();
        }catch(TranslationUnsupportedException error){
            var line=error.Diagnostic.Line;
            reason=(line>0?line.ToString(CultureInfo.InvariantCulture)+" 行目: ":"")+error.Message;
        }catch(Exception error) when(error is FormatException or OverflowException or InvalidOperationException or ArgumentException){
            reason=error.Message;
        }
        return null;
    }

    /// <summary>手続きの定義を読み、C# と動きが変わる所を調べる。どの変換を通った手続きでも、結果は同じ。</summary>
    internal static ProcedureDifferences Differences(string definition){
        using var reader=new StringReader(definition);
        var script=new TSql180Parser(true).Parse(reader,out var errors);
        if(errors.Count!=0||script is not TSqlScript{Batches:[{Statements:[ProcedureStatementBody{StatementList:{} body}]}]}){return new(false,false,false,false);}
        var usage=new Usage();
        body.Accept(usage);
        var types=new VariableTypes();
        script.Accept(types);
        var flow=new ErrorFlow(types.Found);
        flow.Block(body.Statements,guarded:false);
        return new(flow.Continues,flow.QuietComputation,usage.LockHints,usage.UnorderedCursor);
    }

    private static TranslationUnsupportedException Unsupported(TSqlFragment at,string message)=>new("SQLT200",message,at.StartLine,at.StartColumn);

    private TranslatedProcedure Run(){
        if(this.procedure.IsForReplication||this.procedure.ProcedureReference?.Number is not null||this.procedure.MethodSpecifier is not null
            ||this.procedure.StatementList is not{} body){
            throw Unsupported(this.procedure,"複製用・番号付き・外部の手続きは変換できません。");
        }
        if(this.procedure.Parameters.Count!=this.routine.Parameters.Count){
            throw Unsupported(this.procedure,"手続きの引数と目録が一致しません。");
        }
        this.procedure.Accept(this.usage);
        if(this.usage.Problem is{} problem){throw Unsupported(problem.At,problem.Message);}
        var owner=this.ReadOptions();
        var parameters=this.DeclareParameters();
        // 所有者の権限は、変数の宣言よりも先に効かせる。
        if(owner){this.Line($"{Window}.RunAsOwner();");}
        var start=this.code.ToString();
        this.code.Clear();
        IList<TSqlStatement> statements=body.Statements;
        while(statements is [BeginEndBlockStatement{StatementList:{} nested} block]&&block is not BeginEndAtomicBlockStatement){statements=nested.Statements;}
        if(statements.FirstOrDefault() is PredicateSetStatement{Options:SetOptions.NoCount,IsOn:true}){
            this.Line($"{Window}.SuppressRowCountNotification();");
            statements=[..statements.Skip(1)];
        }
        foreach(var assignment in parameters.Assignments){this.Line(assignment);}
        var ended=this.Block(statements,new(false,0,this.observed,true,false));
        if(!ended){this.Leave($"{Window}.ReturnStatus");}
        if(this.binder.Warnings.Count!=0){
            var warning=this.binder.Warnings[0];
            throw new TranslationUnsupportedException(warning.Code,warning.Message,warning.Line,warning.Column);
        }
        foreach(var (type,row) in this.typeRows){this.catalog.ProcedureClasses[type.Schema].TypeRows.Add(type.Name,row);}
        var text=new StringBuilder("{\n").Append(start).Append(this.hoisted).Append(this.code).Append('}');
        return new(parameters.Declaration,text.ToString(),owner){RowTypes=this.rowTypes};
    }

    private bool ReadOptions(){
        var owner=false;
        foreach(var option in this.procedure.Options){
            switch(option){
                case ExecuteAsProcedureOption{ExecuteAs:{ExecuteAsOption:ExecuteAsOption.Caller}}:break;
                case ExecuteAsProcedureOption{ExecuteAs:{ExecuteAsOption:ExecuteAsOption.Owner}}:owner=true;break;
                case ExecuteAsProcedureOption:throw Unsupported(option,"EXECUTE AS に利用者を指定した手続きは変換できません。");
                // 実行計画を使い回さない指定は、結果に関わらない。
                case {OptionKind:ProcedureOptionKind.Recompile}:break;
                default:throw Unsupported(option,$"手続きの指定 {option.OptionKind} は変換できません。");
            }
        }
        return owner;
    }

    // ---- 引数と変数 ----
    private (string Declaration,List<string> Assignments) DeclareParameters(){
        var declared=this.routine.Parameters.OrderBy(static parameter=>parameter.Ordinal).ToArray();
        var declarations=new string[declared.Length];
        var assignments=new List<string>();
        var optional=declared.Length;
        while(optional>0&&!declared[optional-1].IsOutput&&this.procedure.Parameters[optional-1].Value is{} value
            &&Constant(value,this.ParameterType(declared[optional-1],this.procedure.Parameters[optional-1])) is not null){optional--;}
        for(var index=0;index<declared.Length;index++){
            var parameter=declared[index];
            var source=this.procedure.Parameters[index];
            if(!source.VariableName.Value.Equals(parameter.Name,StringComparison.OrdinalIgnoreCase)){throw Unsupported(source,"手続きの引数と目録が一致しません。");}
            var name=this.parameterNames[parameter.Name];
            if(name.TrimStart('@')!=parameter.Name.TrimStart('@')){throw Unsupported(source,$"引数の名前 {parameter.Name} は C# の名前にできません。");}
            if(parameter.IsTableValued){
                var table=this.catalog.TableTypes.FirstOrDefault(item=>parameter.TableType is{} used&&item.Schema==used.Schema&&item.Name==used.Name)
                    ??throw Unsupported(source,$"表の形の引数 {parameter.Name} の型が、取り込んだ表の型にありません。");
                declarations[index]=$"global::Seamless.Collections.IUnorderedEnumerable<{this.AddTyped(parameter.Name,table,name,parameter:true,source).Relation.RowType}> {name}";
                continue;
            }
            var type=this.ParameterType(parameter,source);
            var clr=CSharpEmitter.OutputType(type);
            if(!parameter.IsOutput){
                this.Define(parameter.Name,name,type);
                declarations[index]=$"{clr} {name}";
                if(source.Value is{} initial){
                    declarations[index]=index>=optional?$"{declarations[index]}={Constant(initial,type)}":DefaultAttribute(initial,type)+declarations[index];
                }
                if(Constrain(name,type) is{} assignment){assignments.Add($"{name}={assignment};");}
                continue;
            }
            if(!CanReturn(type)){throw Unsupported(source,$"型 {parameter.Type.SqlTypeName} の OUTPUT 引数は変換できません。");}
            // 参照渡しの引数は、文を包むラムダの中で使えない。変数へ写し、手続きを終えるときに戻す。
            declarations[index]=(source.Value is{} output?DefaultAttribute(output,type):"")+$"ref {clr} {name}";
            var local=name.TrimStart('@')+"Value";
            while(!this.identifiers.Add(local)){local+="_";}
            this.Define(parameter.Name,local,type);
            this.outputs.Add((name,local));
            assignments.Add($"{clr} {local}={Constrain(name,type)??name};");
        }
        return(string.Join(",",declarations),assignments);
    }

    private SqlTypeDescriptor ParameterType(ParameterCatalog parameter,ProcedureParameter source){
        try{return SqlServerRoutineCompiler.ExpressionType(parameter.Type with{RuntimeType=null},this.catalog.DatabaseCollation);}
        catch(Exception error) when(error is NotSupportedException or TranslationUnsupportedException or InvalidOperationException){
            throw Unsupported(source,$"引数 {parameter.Name} の型 {parameter.Type.SqlTypeName} は変換できません。");
        }
    }

    private void Define(string sqlName,string name,SqlTypeDescriptor type){
        this.locals.Add(sqlName,new(name,type));
        this.variables.Add(sqlName,new BoundLiteral(Read(name,type),type));
    }
    // 式の中では、日付は DateTime、hierarchyid はバイト列で計算する。
    internal static string Read(string name,SqlTypeDescriptor type)=>type.Name switch{
        "date"=>$"global::Seamless.Database.SqlServer.Functions.SqlTemporal.FromDateOnly({name})",
        "hierarchyid" or "geometry" or "geography"=>$"global::Seamless.Database.SqlServer.Functions.SqlServerUdtBinary.ToBinary({name})",
        _=>name
    };

    /// <summary>値を型の長さと桁へ合わせる呼び出し。C# の型だけで決まる型では null。</summary>
    internal static string? Constrain(string value,SqlTypeDescriptor type){
        var length=(type.Length??-1).ToString(CultureInfo.InvariantCulture);
        return type.Name switch{
            "nvarchar"=>$"{Variables}.NVarChar({value},{length})",
            "varchar"=>$"{Variables}.VarChar({value},{length})",
            "nchar"=>$"{Variables}.NChar({value},{length})",
            "char"=>$"{Variables}.Char({value},{length})",
            "varbinary"=>$"{Variables}.VarBinary({value},{length})",
            "binary"=>$"{Variables}.Binary({value},{length})",
            "xml"=>$"{Variables}.Xml({value})",
            "decimal"=>$"{Variables}.Decimal({value},{type.Precision??18},{type.Scale??0})",
            "money"=>$"{Variables}.Money({value})",
            "smallmoney"=>$"{Variables}.SmallMoney({value})",
            "datetime"=>$"{Variables}.DateTime({value})",
            "smalldatetime"=>$"{Variables}.SmallDateTime({value})",
            "datetime2"=>$"{Variables}.DateTime2({value},{type.Scale??7})",
            "time" when type.Scale is <7 and var digits=>$"{Variables}.Time({value},{digits})",
            _=>null
        };
    }

    // 接続の出力引数として返せる型。
    private static bool CanReturn(SqlTypeDescriptor type)=>type.Name is not("xml" or "hierarchyid" or "geometry" or "geography" or "sql_variant" or "image" or "text" or "ntext");

    // C# の引数の既定値に書ける定数。引数の型へそのまま代入できないときは null。
    private static string? Constant(ScalarExpression value,SqlTypeDescriptor type){
        if(value is NullLiteral){return "null";}
        if(SqlTypeRules.IsString(type)){return value is StringLiteral or IdentifierLiteral?CSharpNames.String(((Literal)value).Value):null;}
        var (sign,number)=value switch{
            UnaryExpression{UnaryExpressionType:UnaryExpressionType.Negative,Expression:Literal negative}=>("-",negative),
            Literal literal=>("",literal),
            _=>("",null)
        };
        if(number is not(IntegerLiteral or NumericLiteral or RealLiteral)){return null;}
        var text=sign+number.Value;
        const NumberStyles style=NumberStyles.Float;
        var culture=CultureInfo.InvariantCulture;
        return type.Name switch{
            "bit" when number is IntegerLiteral=>number.Value.All(static digit=>digit=='0')?"false":"true",
            "tinyint" when number is IntegerLiteral&&byte.TryParse(text,style,culture,out _)=>text,
            "smallint" when number is IntegerLiteral&&short.TryParse(text,style,culture,out _)=>text,
            "int" when number is IntegerLiteral&&int.TryParse(text,style,culture,out _)=>text,
            // int に収まらない整数は、小数の定数として読まれる。
            "bigint" when number is not RealLiteral&&long.TryParse(text,style,culture,out _)=>text+"L",
            "decimal" or "money" or "smallmoney" when number is not RealLiteral&&decimal.TryParse(text,style,culture,out _)=>text.TrimEnd('.')+"m",
            "float" when double.TryParse(text,style,culture,out var real)&&double.IsFinite(real)=>real.ToString("R",culture)+"d",
            "real" when float.TryParse(text,style,culture,out var single)&&float.IsFinite(single)=>single.ToString("R",culture)+"f",
            _=>null
        };
    }
    // C# では、参照渡しの引数と、後ろに必須の引数がある引数には既定値を書けない。標準の属性で示す。
    // 属性に小数とバイト列は書けないので、文字で書く。読むときは引数の型で決まる。
    private static string DefaultAttribute(ScalarExpression value,SqlTypeDescriptor type){
        const string attribute="global::System.ComponentModel.DefaultValue";
        if(Constant(value,type) is{} constant){return $"[{attribute}({(constant.EndsWith('m')?CSharpNames.String(constant[..^1]):constant)})]";}
        var negative=value is UnaryExpression{UnaryExpressionType:UnaryExpressionType.Negative};
        return (negative?((UnaryExpression)value).Expression:value) switch{
            IntegerLiteral number when int.TryParse((negative?"-":"")+number.Value,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var integer)
                =>FormattableString.Invariant($"[{attribute}({integer})]"),
            // 値の型も残る sql_variant のほかは、小数でも浮動小数でも同じ値になる。
            Literal{LiteralType:LiteralType.Integer or LiteralType.Numeric or LiteralType.Real} number when type.Name!="sql_variant"&&double.Parse(number.Value,CultureInfo.InvariantCulture) is var real&&double.IsFinite(real)
                =>FormattableString.Invariant($"[{attribute}({(negative?-real:real):R}d)]"),
            BinaryLiteral bytes when type.Name is "binary" or "varbinary"=>$"[{attribute}({CSharpNames.String(bytes.Value[2..])})]",
            Literal{LiteralType:LiteralType.String or LiteralType.Identifier} text when type.Name is not("binary" or "varbinary")=>$"[{attribute}({CSharpNames.String(text.Value)})]",
            _=>throw Unsupported(value,"引数の既定値のこの形は変換できません。")
        };
    }

    // 変数の名前は手続きの外から見えないので、C# のほかの名前とぶつかるときは番号を付ける。
    private string Identifier(string sqlName)=>this.Unused(CSharpNames.Identifier(sqlName.TrimStart('@')));
    private string Unused(string name){
        var candidate=name;
        for(var number=2;!this.identifiers.Add(candidate.TrimStart('@'));number++){candidate=name.TrimStart('@')+number.ToString(CultureInfo.InvariantCulture);}
        return candidate;
    }

    // ---- 文 ----
    /// <param name="Protected">TRY の中か。中では、エラーを CATCH へ投げる。</param>
    /// <param name="Depth">入れ子の深さ。</param>
    /// <param name="Lines">行番号を残すか。</param>
    /// <param name="Top">手続きの一番外側の文か。</param>
    /// <param name="Reads">この並びの直後の文が @@ROWCOUNT か @@ERROR を読むか。</param>
    private readonly record struct Position(bool Protected,int Depth,bool Lines,bool Top,bool Reads){
        internal Position Inner=>this with{Depth=this.Depth+1,Top=false};
    }

    private void Line(string text){
        this.code.Append(' ',this.indent*4).Append(text).Append('\n');
    }
    private void Open(string text){
        this.Line(text+"{");
        this.indent++;
    }
    private void Close(string suffix=""){
        this.indent--;
        this.Line("}"+suffix);
    }

    /// <summary>並んだ文を訳す。必ず手続きを終える並びなら true。</summary>
    private bool Block(IList<TSqlStatement> statements,Position position){
        if(position.Depth>MaximumDepth){throw Unsupported(statements[0],"文の入れ子が深すぎます。");}
        for(var index=0;index<statements.Count;index++){
            var reads=index+1<statements.Count?Usage.ReadsState(statements[index+1]):position.Reads;
            if(this.TryCursor(statements,ref index,position with{Reads=reads})){continue;}
            // 終わりの後ろの文は実行されない。
            if(this.WorkStatement(statements,index,position with{Reads=reads})){continue;}
            if(this.Statement(statements[index],position with{Reads=reads})){
                this.LeaveWorkTables(statements);
                return true;
            }
        }
        this.LeaveWorkTables(statements);
        return false;
    }
    private bool Child(TSqlStatement statement,Position position)=>
        this.Block(statement is BeginEndBlockStatement{StatementList:{} block} and not BeginEndAtomicBlockStatement?block.Statements:[statement],position.Inner);

    private bool Statement(TSqlStatement statement,Position position){
        this.CheckSequences(statement);
        this.ReadClock(statement);
        if(position.Lines&&statement is not(BeginEndBlockStatement or TryCatchStatement or DeclareVariableStatement or PrintStatement)){
            this.Line($"{Window}.Line={statement.StartLine.ToString(CultureInfo.InvariantCulture)};");
        }
        switch(statement){
            case BeginEndAtomicBlockStatement:
                throw Unsupported(statement,"BEGIN ATOMIC は変換できません。");
            case BeginEndBlockStatement block:
                return this.Block(block.StatementList.Statements,position with{Depth=position.Depth+1});
            case DeclareVariableStatement declaration:
                this.Declare(declaration,position);
                return false;
            case SetVariableStatement assignment:
                this.Set(assignment,position);
                return false;
            case IfStatement branch:
                return this.If(branch,position);
            case WhileStatement loop:
                this.While(loop,position);
                return false;
            case BreakStatement:
                this.Line("break;");
                return true;
            case ContinueStatement:
                this.Line("continue;");
                return true;
            case ReturnStatement exit:
                this.Return(exit);
                return true;
            case PrintStatement print:
                this.Line($"{Window}.Print({this.PrintText(print)});");
                return false;
            case TryCatchStatement block:
                return this.Try(block,position);
            case ThrowStatement{ErrorNumber:null}:
                this.Line($"{Window}.Throw();");
                return false;
            case ThrowStatement raise:
                this.Line($"{Window}.Throw({this.Argument(raise.ErrorNumber,SqlTypeRules.Int)}??0,{this.Argument(raise.Message,SqlTypeRules.NVarChar(2048,this.catalog.DatabaseCollation))}??\"\",{this.Argument(raise.State,SqlTypeRules.Int)}??0);");
                return false;
            case RaiseErrorStatement raise:
                this.RaiseError(raise,position);
                return false;
            case BeginTransactionStatement{Distributed:false,MarkDefined:false} begin:
                if(begin.Name is not null){this.transactionName??=this.Name(begin.Name);}
                this.Line($"{Window}.BeginTransaction();");
                return false;
            case CommitTransactionStatement{DelayedDurabilityOption:OptionState.NotSet}:
                this.Line($"{Window}.CommitTransaction();");
                return false;
            case RollbackTransactionStatement rollback:
                this.Rollback(rollback,position);
                return false;
            case SaveTransactionStatement save:
                var savepoint=this.Name(save.Name);
                this.savepoints.Add(savepoint);
                this.Line($"{Window}.SaveTransaction({CSharpNames.String(savepoint)});");
                return false;
            case PredicateSetStatement setting:
                this.Setting(setting);
                return false;
            case SetIdentityInsertStatement setting:
                this.ExplicitNumbers(setting,position);
                return false;
            case TruncateTableStatement{TableName.BaseIdentifier.Value:['#',..] name,PartitionRanges.Count:0} truncate:
                // 行数の知らせは出ない。
                this.Line($"{Window}.Complete({this.FindWork(name,truncate).Local}.Truncate());");
                return false;
            case TruncateTableStatement{PartitionRanges.Count:0} truncate:
                this.Line($"{Window}.Truncate({this.WriteTarget(new NamedTableReference{SchemaObject=truncate.TableName}).Target});");
                return false;
            case SelectStatement select:
                this.Named(select,()=>this.Select(select,position));
                return false;
            case InsertStatement insert:
                this.Named(insert,()=>this.Write(insert.InsertSpecification.Target,()=>this.Insert(insert)));
                return false;
            case UpdateStatement update:
                this.Named(update,()=>this.Write(UpdatedTable(update.UpdateSpecification.Target,update.UpdateSpecification.FromClause),()=>this.Update(update)));
                return false;
            case DeleteStatement delete:
                this.Named(delete,()=>this.Write(UpdatedTable(delete.DeleteSpecification.Target,delete.DeleteSpecification.FromClause),()=>this.Delete(delete)));
                return false;
            case MergeStatement merge:
                this.Named(merge,()=>this.Write(merge.MergeSpecification.Target,()=>this.Merge(merge)));
                return false;
            case ExecuteStatement execute:
                this.Execute(execute,position);
                return false;
            default:
                throw Unsupported(statement,StatementReason(statement));
        }
    }
    // 1つの SQL の文の中では、現在の日時はどこでも同じ。2回以上読むか、行ごとに読む文では、文の前で1度だけ読む。
    private void ReadClock(TSqlStatement statement){
        TSqlFragment? part=statement switch{
            IfStatement branch=>branch.Predicate,
            WhileStatement loop=>loop.Predicate,
            BeginEndBlockStatement or TryCatchStatement=>null,
            _=>statement
        };
        var usage=new ClockUsage();
        part?.Accept(usage);
        var names=new Dictionary<string,string>(StringComparer.Ordinal);
        if(usage.Count>1||usage.Count==1&&usage.ReadsRows){
            if(statement is WhileStatement){throw Unsupported(part!,"WHILE の条件で、現在の日時を2回以上か行ごとに読む形は変換できません。先に変数へ入れてください。");}
            foreach(var (used,member,name) in new[]{(usage.Local,"Now","now"),(usage.Utc,"UtcNow","utcNow")}){
                if(!used){continue;}
                var local=this.Unused(name);
                this.Line($"var {local}=global::System.DateTime.{member};");
                names.Add(member,local);
            }
        }
        this.emitter.Clock=member=>names.GetValueOrDefault(member)??"global::System.DateTime."+member;
    }
    private sealed class ClockUsage:TSqlFragmentVisitor{
        internal int Count{get;private set;}
        internal bool Local{get;private set;}
        internal bool Utc{get;private set;}
        internal bool ReadsRows{get;private set;}
        public override void Visit(FunctionCall node){
            if(node.CallTarget is not null){return;}
            switch(node.FunctionName.Value.ToUpperInvariant()){
                case "GETDATE" or "SYSDATETIME":this.Count++;this.Local=true;break;
                case "GETUTCDATE" or "SYSUTCDATETIME":this.Count++;this.Utc=true;break;
            }
        }
        public override void Visit(ParameterlessCall node){
            if(node.ParameterlessCallType==ParameterlessCallType.CurrentTimestamp){this.Count++;this.Local=true;}
        }
        public override void Visit(FromClause node)=>this.ReadsRows=true;
        public override void Visit(UpdateSpecification node)=>this.ReadsRows=true;
        public override void Visit(DeleteSpecification node)=>this.ReadsRows=true;
        public override void Visit(MergeSpecification node)=>this.ReadsRows=true;
    }
    private static string StatementReason(TSqlStatement statement)=>statement switch{
        DeclareCursorStatement or OpenCursorStatement or FetchCursorStatement or CloseCursorStatement or DeallocateCursorStatement=>"この形のカーソルは変換できません。",
        CreateTableStatement or DropTableStatement=>"一時表のほかの表の作成と削除は変換できません。",
        AlterTableStatement=>"表の定義の変更は変換できません。必要なら、スキーマの変更として別に行ってください。",
        IndexStatement or DropIndexStatement=>"索引の定義の変更は変換できません。",
        GoToStatement or LabelStatement=>"GOTO は変換できません。",
        WaitForStatement=>"WAITFOR は変換できません。",
        SetTransactionIsolationLevelStatement=>"取引の分離レベルの指定は、まだ変換できません。",
        ExecuteAsStatement or RevertStatement=>"実行する利用者の切り替えは変換できません。",
        UpdateStatisticsStatement=>"統計情報の更新は SeamlessDB に無い処理です。",
        TruncateTableStatement=>"パーティションを選ぶ TRUNCATE TABLE は、まだ変換できません。",
        _=>$"この文 ({statement.GetType().Name.Replace("Statement","",StringComparison.Ordinal)}) は変換できません。"
    };

    private void Declare(DeclareVariableStatement statement,Position position){
        foreach(var variable in statement.Declarations){
            var sqlName=variable.VariableName.Value;
            if(this.locals.ContainsKey(sqlName)||this.works.ContainsKey(sqlName)){throw Unsupported(variable,$"変数 {sqlName} を2度宣言しています。");}
            if(this.FindTableType(variable.DataType) is{} table){
                if(position.Reads){throw Unsupported(variable,"表の変数の宣言のすぐ後で、前の文の @@ROWCOUNT か @@ERROR を読む形は変換できません。");}
                this.PlaceVariable(this.WorkDeclaration(sqlName,this.AddTyped(sqlName,table,this.Identifier(sqlName),parameter:false,variable),[]),position);
                continue;
            }
            var type=this.LocalType(variable.DataType);
            var name=this.Identifier(sqlName);
            var declaration=$"{CSharpEmitter.OutputType(type)} {name}={Constrain("null",type)??"null"};";
            // T-SQL の変数は宣言した後ろの全部から見える。中かっこの中で宣言したものは、手続きの先頭へ出す。
            if(position.Top){this.Line(declaration);}
            else{this.hoisted.Append("    ").Append(declaration).Append('\n');}
            this.Define(sqlName,name,type);
            if(variable.Value is{} initial){this.Assign(sqlName,initial,position);}
        }
    }
    private SqlTypeDescriptor LocalType(DataTypeReference reference){
        var type=this.binder.LocalVariableType(reference);
        if(type.Name is "text" or "ntext" or "image" or "timestamp" or "rowversion"){throw Unsupported(reference,$"型 {type.Name} の変数は変換できません。");}
        return type;
    }

    private void Set(SetVariableStatement statement,Position position){
        if(statement.FunctionCallExists||statement.CursorDefinition is not null||statement.Identifier is not null){throw Unsupported(statement,"SET のこの形は変換できません。");}
        this.Assign(statement.Variable.Name,Compound(new VariableReference{Name=statement.Variable.Name},statement.AssignmentKind,statement.Expression,statement),position);
    }
    // x+=y は x=x+(y) と同じ。
    internal static ScalarExpression Compound(ScalarExpression target,AssignmentKind kind,ScalarExpression value,TSqlFragment at)=>kind==AssignmentKind.Equals?value
        :new BinaryExpression{
            FirstExpression=target,SecondExpression=new ParenthesisExpression{Expression=value},
            BinaryExpressionType=kind switch{
                AssignmentKind.AddEquals=>BinaryExpressionType.Add,
                AssignmentKind.SubtractEquals=>BinaryExpressionType.Subtract,
                AssignmentKind.MultiplyEquals=>BinaryExpressionType.Multiply,
                AssignmentKind.DivideEquals=>BinaryExpressionType.Divide,
                AssignmentKind.ModEquals=>BinaryExpressionType.Modulo,
                _=>throw Unsupported(at,"この代入の演算子は変換できません。")
            }
        };
    private void Assign(string sqlName,ScalarExpression expression,Position position){
        var text=this.Assignment(sqlName,expression)+";";
        if(position.Reads||ReadsClock(text)){text+=$"{Window}.Complete(1);";}
        this.Line(text);
    }
    // 時刻は文ごとに読み直す。同じ文の中では同じ値になるので、読んだ文の終わりを必ず知らせる。
    private const string Clock=Window+".Session";
    // 文の終わりを窓口へ知らせる必要がある式。時刻は、1つの文で1回だけ決まる。
    private static bool ReadsClock(string code)=>code.Contains(Clock,StringComparison.Ordinal);
    private string Assignment(string sqlName,ScalarExpression expression){
        var target=this.Variable(sqlName,expression);
        return $"{target.Name}={this.Value(this.binder.BindScalar(expression,this.scope,aggregateAllowed:false),target.Type,expression)}";
    }
    private Local Variable(string sqlName,TSqlFragment at)=>this.locals.TryGetValue(sqlName,out var local)?local:throw Unsupported(at,$"宣言されていない変数 {sqlName}。");

    /// <summary>値を、変数の型の C# の値にする。</summary>
    private string Value(BoundExpression value,SqlTypeDescriptor target,TSqlFragment at)=>Assigned(this.binder,this.emitter,value,target,at);
    internal static string Assigned(SqlBinder binder,CSharpEmitter emitter,BoundExpression value,SqlTypeDescriptor target,TSqlFragment at){
        var source=value.Type;
        if(SqlTypeRules.IsNull(source)){return "null";}
        if(SqlTypeRules.IsString(source)&&SqlTypeRules.IsString(target)||SqlTypeRules.IsBinary(source)&&SqlTypeRules.IsBinary(target)){
            var text=emitter.VariableResult(value);
            return source.Name==target.Name&&source.Length==target.Length?text:Constrain(text,target)??text;
        }
        return emitter.VariableResult(binder.Convert(value,target,at,explicitConversion:true));
    }
    private string Argument(ScalarExpression expression,SqlTypeDescriptor target)=>this.Value(this.binder.BindScalar(expression,this.scope,aggregateAllowed:false),target,expression);

    private string Condition(BooleanExpression predicate)=>this.emitter.ConditionResult(this.binder.BindBoolean(predicate,this.scope,aggregateAllowed:false));
    // 条件も1つの文なので、その後の @@ROWCOUNT は 0 になる。続く文が読むときと、条件が時刻を読むときだけ書く。
    private static bool Completes(string condition,params TSqlStatement?[] next)=>ReadsClock(condition)||next.Any(static statement=>statement is not null&&Usage.ReadsState(First(statement)));
    private static TSqlStatement First(TSqlStatement statement){
        while(statement is BeginEndBlockStatement{StatementList.Statements:[var first,..]}){statement=first;}
        return statement;
    }
    private bool If(IfStatement branch,Position position){
        var condition=this.Condition(branch.Predicate);
        var completes=Completes(condition,branch.ThenStatement,branch.ElseStatement)||position.Reads&&branch.ElseStatement is null;
        this.Open($"if({condition})");
        if(completes){this.Line($"{Window}.Complete(0);");}
        var ends=this.Child(branch.ThenStatement,position);
        if(branch.ElseStatement is null&&!completes){
            this.Close();
            return false;
        }
        this.Close("else{");
        this.indent++;
        if(completes){this.Line($"{Window}.Complete(0);");}
        ends&=branch.ElseStatement is{} other&&this.Child(other,position);
        this.Close();
        return ends;
    }
    private void While(WhileStatement loop,Position position){
        var condition=this.Condition(loop.Predicate);
        var completes=Completes(condition,loop.Statement)||position.Reads;
        this.Open($"while({condition})");
        if(completes){this.Line($"{Window}.Complete(0);");}
        // 繰り返しの最後の文の次は、条件か最初の文。
        this.loops++;
        this.Child(loop.Statement,position with{Reads=position.Reads||Usage.ReadsState(loop)});
        this.loops--;
        this.Close();
        if(completes){this.Line($"{Window}.Complete(0);");}
    }
    private void Return(ReturnStatement exit){
        if(exit.Expression is not{} expression){
            this.Leave($"{Window}.ReturnStatus");
            return;
        }
        var value=expression;
        while(value is ParenthesisExpression parenthesis){value=parenthesis.Expression;}
        if(value is not(IntegerLiteral or VariableReference or GlobalVariableExpression or UnaryExpression{Expression:IntegerLiteral})){
            throw Unsupported(exit,"RETURN の値は、数か変数にしてください。");
        }
        var bound=this.binder.BindScalar(value,this.scope,aggregateAllowed:false);
        this.Leave($"{this.Value(bound,SqlTypeRules.Int,expression)}??0");
    }
    private void Leave(string status){
        foreach(var (parameter,local) in this.outputs){this.Line($"{parameter}={local};");}
        this.Line($"return {status};");
    }

    private bool Try(TryCatchStatement block,Position position){
        var error=this.emitter.Variable("error");
        var lines=this.usage.ObservesLines||position.Lines;
        this.Open("try");
        this.Open($"using({Window}.EnterTry())");
        var outside=this.retried;
        this.retried|=this.loops>0;
        this.tries.Push(block);
        var ends=this.Block(block.TryStatements?.Statements??[],position.Inner with{Protected=true,Lines=lines});
        this.tries.Pop();
        this.retried=outside;
        this.Close();
        this.Close($"catch(global::System.Exception {error}) when({Window}.CanCatch({error})){{");
        this.indent++;
        this.Open($"using({Window}.EnterCatch({error}))");
        ends&=this.Block(block.CatchStatements?.Statements??[],position.Inner);
        this.Close();
        this.Close();
        return ends;
    }

    private void RaiseError(RaiseErrorStatement raise,Position position){
        if(raise.RaiseErrorOptions is not(RaiseErrorOptions.None or RaiseErrorOptions.NoWait)){throw Unsupported(raise,"RAISERROR のこの指定は変換できません。");}
        var message=this.binder.BindScalar(raise.FirstParameter,this.scope,aggregateAllowed:false);
        if(!SqlTypeRules.IsString(message.Type)){throw Unsupported(raise,"RAISERROR に登録済みのメッセージ番号を使う形は変換できません。");}
        var text=this.emitter.ScalarResult(message);
        var arguments=raise.OptionalParameters.Select(argument=>{
            var value=this.binder.BindScalar(argument,this.scope,aggregateAllowed:false);
            if(!SqlTypeRules.IsInteger(value.Type)&&!SqlTypeRules.IsString(value.Type)&&!SqlTypeRules.IsNull(value.Type)){throw Unsupported(argument,"RAISERROR に埋め込む値の型は、整数か文字にしてください。");}
            return this.emitter.ScalarResult(value);
        }).ToArray();
        // 書式の記号が無くても、%% は % になる。
        if(arguments.Length>0||raise.FirstParameter is not StringLiteral literal||literal.Value.Contains('%')){
            text=$"global::Seamless.Database.SqlServer.Functions.SqlMessage.Format({string.Join(",",[text,..arguments])})";
        }
        this.Line($"{Window}.RaiseError({text},{this.Argument(raise.SecondParameter,SqlTypeRules.Int)}??0,{this.Argument(raise.ThirdParameter,SqlTypeRules.Int)}??0);");
    }

    private string Name(IdentifierOrValueExpression? name)=>name switch{
        {Identifier:{} identifier}=>identifier.Value,
        {ValueExpression:StringLiteral text}=>text.Value,
        _=>throw Unsupported(name!,"取引の名前に変数を使う形は変換できません。")
    };
    private void Rollback(RollbackTransactionStatement rollback,Position position){
        if(rollback.Name is null){
            this.Line($"{Window}.RollbackTransaction();");
            return;
        }
        var name=this.Name(rollback.Name);
        if(this.savepoints.Contains(name)){this.Line($"{Window}.RollbackTransaction({CSharpNames.String(name)});");}
        else if(name.Equals(this.transactionName,StringComparison.Ordinal)){this.Line($"{Window}.RollbackTransaction();");}
        else{throw Unsupported(rollback,$"この手続きで始めていない取引 {name} の取り消しは変換できません。");}
    }

    private void Setting(PredicateSetStatement setting){
        switch(setting.Options){
            case SetOptions.NoCount when setting.IsOn:
                this.Line($"{Window}.SuppressRowCountNotification();");
                break;
            case SetOptions.XactAbort:
                this.Line($"{Window}.StopOnError={(setting.IsOn?"true":"false")};");
                break;
            case SetOptions.AnsiWarnings:
                // 失敗した計算を NULL にして続ける設定。変換した C# ではいつもエラーになり、そのことを下見で知らせる。
                break;
            default:
                throw Unsupported(setting,$"SET {setting.Options} {(setting.IsOn?"ON":"OFF")} は変換できません。");
        }
    }

    private string PrintText(PrintStatement print){
        var expression=this.binder.BindScalar(print.Expression,this.scope,aggregateAllowed:false);
        if(SqlTypeRules.IsNull(expression.Type)){return "null";}
        if(SqlTypeRules.IsString(expression.Type)){return this.emitter.ScalarResult(expression);}
        return this.emitter.ScalarResult(this.binder.Convert(expression,SqlTypeRules.VarChar(8000,this.catalog.DatabaseCollation),print.Expression,explicitConversion:true));
    }

    // ---- 問い合わせ ----
    // WITH の名前は、その文の中だけで使える。
    private void Named(StatementWithCtesAndXmlNamespaces statement,Action translate){
        this.maximumRecursion=100;
        foreach(var hint in statement.OptimizerHints){
            if(hint is LiteralOptimizerHint{HintKind:OptimizerHintKind.MaxRecursion,Value:IntegerLiteral limit}
                &&int.TryParse(limit.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var maximum)&&maximum<=32767){
                this.maximumRecursion=maximum;
                continue;
            }
            // 実行計画だけに関わる指定は外してよい。
            if(hint.HintKind is not(OptimizerHintKind.Recompile or OptimizerHintKind.MaxDop or OptimizerHintKind.OptimizeFor or OptimizerHintKind.KeepPlan
                or OptimizerHintKind.KeepFixedPlan or OptimizerHintKind.ForceOrder or OptimizerHintKind.LoopJoin or OptimizerHintKind.HashJoin or OptimizerHintKind.MergeJoin
                or OptimizerHintKind.OrderGroup or OptimizerHintKind.HashGroup)){
                throw Unsupported(hint,"問い合わせのこの指定は変換できません。");
            }
        }
        try{
            if(statement.WithCtesAndXmlNamespaces is{} with){this.recursion=this.binder.UseNames(with,this.emitter.Variable);}
            translate();
        }finally{
            this.recursion=null;
            this.binder.ForgetNames();
        }
    }
    private string Rows(BoundQuery query,Func<IReadOnlyList<BoundExpression>,IEnumerable<BoundExpression>>? project=null,Func<IReadOnlyList<string>,string>? row=null){
        var rows=this.emitter.ProcedureRows(query,project,row);
        if(this.recursion is not{} parts){return rows;}
        return $"global::Seamless.Database.SqlServer.Functions.SqlRecursiveCte.Project({this.emitter.RecursiveCteRows(parts.Anchor,parts.Types)},"
            +$"{parts.Input}=>{this.emitter.RecursiveCteRows(parts.Step,parts.Types)},{parts.Output}=>{rows},{this.maximumRecursion.ToString(CultureInfo.InvariantCulture)})";
    }
    private void CheckRecursion(TSqlFragment at){
        if(this.recursion is not null){throw Unsupported(at,"自分自身を使う WITH を、行の条件や書き込む値の中で使う形は、まだ変換できません。");}
    }
    private void Select(SelectStatement select,Position position){
        if(select.Into is{} into){
            this.SelectInto(select,into);
            return;
        }
        if(select.ComputeClauses.Count!=0||select.On is not null){throw Unsupported(select,"この SELECT は変換できません。");}
        if(select.QueryExpression is QuerySpecification query&&query.SelectElements.Any(static element=>element is SelectSetVariable)){
            this.SelectAssignment(query,position);
            return;
        }
        this.Line($"{Window}.Write({this.Results(select.QueryExpression)});");
    }
    private string Results(QueryExpression query){
        var (bound,order,resultColumns,top)=this.binder.BindProcedureResult(query);
        return this.ResultSetOf([..bound.Items.Select(static item=>(item.Name,item.Expression.Type))],this.Rows(bound),order,resultColumns,top);
    }
    private string ResultSetOf(IReadOnlyList<(string Name,SqlTypeDescriptor Type)> items,string rows,IReadOnlyList<(int Column,bool Descending)> order,int resultColumns,int? top){
        var result=CSharpEmitter.ResultRows(items,rows);
        if(order.Count>0){
            var keys=string.Join(",",order.Select(static key=>$"({Number(key.Column)},{(key.Descending?"true":"false")})"));
            result+=$".WithSqlOrder({(resultColumns==items.Count?"":CSharpEmitter.ShownColumns(this.emitter.Variable("row"),resultColumns)+",")}{keys})";
        }
        return top.HasValue?result+$".WithSqlTop({Number(top)})":result;
    }
    private static string Number(int? value)=>value?.ToString(CultureInfo.InvariantCulture)??"null";
    private void SelectAssignment(QuerySpecification query,Position position){
        var assignments=query.SelectElements.Select(static element=>element as SelectSetVariable
            ??throw Unsupported(element,"変数への代入と結果の列を混ぜた SELECT は変換できません。")).ToArray();
        if(query.FromClause is null&&query.WhereClause is null&&query.TopRowFilter is null&&this.recursion is null){
            var text=string.Join(";",assignments.Select(item=>this.Assignment(item.Variable.Name,Compound(item.Variable,item.AssignmentKind,item.Expression,item))))+";";
            if(position.Reads||ReadsClock(text)){text+=$"{Window}.Complete(1);";}
            this.Line(text);
            return;
        }
        var rows=new QuerySpecification{
            FromClause=query.FromClause,WhereClause=query.WhereClause,GroupByClause=query.GroupByClause,HavingClause=query.HavingClause,
            UniqueRowFilter=query.UniqueRowFilter,TopRowFilter=query.TopRowFilter,OrderByClause=query.OrderByClause,OffsetClause=query.OffsetClause
        };
        foreach(var item in assignments){
            rows.SelectElements.Add(new SelectScalarExpression{Expression=Compound(item.Variable,item.AssignmentKind,item.Expression,item)});
        }
        var row=this.emitter.Variable("row");
        if(query.OrderByClause is null&&query.TopRowFilter is null&&query.UniqueRowFilter!=UniqueRowFilter.Distinct&&this.recursion is null){
            if(this.binder.BindQuery(rows,null) is not BoundSelect bound){throw Unsupported(query,"この SELECT は変換できません。");}
            var values=bound.Items.Select((item,index)=>(item.Expression.Type,bound.Items.Count==1?row:$"{row}.Item{(index+1).ToString(CultureInfo.InvariantCulture)}"));
            this.Line($"{Window}.Assign({this.emitter.ScalarAssignmentRows(bound)},{row}=>{{{Body(values)}}});");
            return;
        }
        var result=this.Results(rows);
        this.Line($"{Window}.Assign({result},{row}=>{{{Body(ResultValues(this.binder.BindProcedureResult(rows),row))}}});");

        string Body(IEnumerable<(SqlTypeDescriptor Type,string Code)> values)=>string.Concat(values.Select((value,index)=>{
            var target=this.Variable(assignments[index].Variable.Name,assignments[index]);
            return $"{target.Name}={this.Value(new BoundLiteral(value.Code,value.Type),target.Type,assignments[index])};";
        }));
    }

    // 結果セットの1行の中の、値の型と読み方。
    private static IReadOnlyList<(SqlTypeDescriptor Type,string Code)> ResultValues((BoundQuery Query,(int Column,bool Descending)[] Order,int ResultColumns,int? Top) result,string row)=>
        [..result.Query.Items.Take(result.ResultColumns).Select((item,index)=>(item.Expression.Type,ResultValue(row,index,result.ResultColumns,item.Expression.Type)))];
    private static string ResultValue(string row,int index,int count,SqlTypeDescriptor type){
        var code=count==1?row:$"{row}.Item{Number(index+1)}";
        return type.Name=="date"?Read(code,type):code;
    }

    // ---- 表の書き込み ----
    // 書き込みの文は、それ自身の取引の中で動く。文の中で読む @@TRANCOUNT は1つ多く、XACT_STATE() は1になる。
    private void Write(TableReference written,Func<string> translate){
        if(IsWorkTable(written)){
            this.WriteWorkTable(written,translate);
            return;
        }
        const string functions="global::Seamless.Database.SqlServer.Functions.SystemFunctions";
        var (count,transaction)=(this.state["@@TRANCOUNT"],this.state["XACT_STATE"]);
        this.state["@@TRANCOUNT"]=new BoundLiteral($"(int?){functions}.TransactionCountInWrite({Window}.TransactionCount)",count.Type);
        this.state["XACT_STATE"]=new BoundLiteral($"(short?){functions}.TransactionStateInWrite({Window}.TransactionState)",transaction.Type);
        try{this.Line(translate()+";");}
        finally{(this.state["@@TRANCOUNT"],this.state["XACT_STATE"])=(count,transaction);}
    }
    private (CatalogRelation Relation,string Target) WriteTarget(TableReference reference){
        if(IsWorkTable(reference)){throw Unsupported(reference,"OUTPUT の行を表の変数や一時表へ書く形は、まだ変換できません。");}
        if(reference is not NamedTableReference{SchemaObject:{} name,TableSampleClause:null,TemporalClause:null}){throw Unsupported(reference,"この書き込み先は、まだ変換できません。");}
        if(name.ServerIdentifier is not null||name.DatabaseIdentifier is not null){throw Unsupported(reference,"別のデータベースへの書き込みは変換できません。");}
        if(this.binder.NamedQuery(name)>=0){throw Unsupported(reference,"WITH で名前を付けた問い合わせへの書き込みは、まだ変換できません。");}
        var relation=this.catalog.Find(name.SchemaIdentifier?.Value??this.catalog.DefaultSchema,name.BaseIdentifier.Value)
            ??throw Unsupported(reference,$"表 {name.BaseIdentifier.Value} が見つかりません。");
        if(relation.IsView){throw Unsupported(reference,$"ビュー {relation.Name} への書き込みは変換できません。");}
        return(relation,CSharpNames.String(relation.Schema)+","+CSharpNames.String(relation.Name));
    }
    private static CatalogColumn Column(CatalogRelation relation,ColumnReferenceExpression? reference,TSqlFragment at){
        var name=reference?.MultiPartIdentifier?.Identifiers[^1].Value;
        return relation.Columns.FirstOrDefault(column=>column.Name.Equals(name,StringComparison.OrdinalIgnoreCase))
            ??throw Unsupported(at,$"列 {name} が {relation.Schema}.{relation.Name} にありません。");
    }
    private static void CheckWrite(DataModificationSpecification specification){
        if(specification.TopRowFilter is{} top){throw Unsupported(top,"TOP の付いた書き込みは、まだ変換できません。");}
        if(specification.OutputClause is{} output){throw Unsupported(output,"OUTPUT の付いた書き込みは、まだ変換できません。");}
        if(specification.OutputIntoClause is{} into&&specification is not UpdateSpecification){throw Unsupported(into,"OUTPUT の付いた書き込みは、まだ変換できません。");}
    }
    /// <summary>列を書かない INSERT が値を入れる列。番号と計算列を除いた全部で、表の順に並ぶ。</summary>
    private static CatalogColumn[] Unlisted(CatalogRelation relation)=>[..relation.Columns.Where(static column=>!column.IsIdentity&&!column.IsComputed)];
    private string Insert(InsertStatement statement){
        var insert=statement.InsertSpecification;
        CheckWrite(insert);
        if(IsWorkTable(insert.Target)){return this.InsertWork(insert);}
        var (relation,target)=this.WriteTarget(insert.Target);
        CatalogColumn[] columns=[..insert.Columns.Select(column=>Column(relation,column,column))];
        string rows;
        switch(insert.InsertSource){
            case ValuesInsertSource{IsDefaultValues:true}:
                rows=$"[{CSharpEmitter.RowValue([])}]";
                break;
            case ValuesInsertSource values:{
                this.CheckRecursion(values);
                Unnamed(values.RowValues[0].ColumnValues.Count);
                // DEFAULT と書いた列は、列を書かないのと同じ。
                var omitted=Enumerable.Range(0,columns.Length).Where(index=>values.RowValues.All(row=>row.ColumnValues[index] is DefaultLiteral)).ToHashSet();
                var kept=Enumerable.Range(0,columns.Length).Where(index=>!omitted.Contains(index)).ToArray();
                // 列を1つも書かない INSERT は、T-SQL では1行ずつしか書けない。
                if(kept.Length==0&&values.RowValues.Count>1){throw Unsupported(values,"全部の列が DEFAULT の行を、1つの INSERT で2行以上入れる形は変換できません。");}
                var bound=values.RowValues.Select(row=>{
                    if(row.ColumnValues.Count!=columns.Length){throw Unsupported(row,"INSERT の列と値の数が違います。");}
                    return kept.Select(index=>row.ColumnValues[index] is DefaultLiteral literal?throw Unsupported(literal,"一部の行だけの DEFAULT は変換できません。")
                        :this.binder.BindScalar(row.ColumnValues[index],this.scope,aggregateAllowed:false)).ToArray();
                }).ToArray();
                if(bound.Length>1){
                    // 行が2つ以上あるときは、列ごとに全部の行の型をそろえてから書き込む。
                    for(var item=0;item<kept.Length;item++){
                        var type=bound.Aggregate(SqlTypeRules.Null,(current,row)=>SqlTypeRules.Common(current,row[item].Type));
                        foreach(var row in bound){row[item]=this.binder.Convert(row[item],type,values);}
                    }
                }
                // 1つでも変換する列は、定数の行も変換する。行の型を、全部の行で同じにするため。
                var places=kept.Select(index=>values.RowValues.Select(row=>row.ColumnValues[index]).FirstOrDefault(static value=>!IsLiteral(value))).ToArray();
                rows="["+string.Join(",",bound.Select((row,line)=>CSharpEmitter.RowValue([..row.Select((value,item)=>
                    this.RowValue(this.ForColumn(value,columns[kept[item]],places[item]??values.RowValues[line].ColumnValues[kept[item]]),columns[kept[item]]))])))+"]";
                columns=[..columns.Where((_,index)=>!omitted.Contains(index))];
                break;
            }
            case SelectInsertSource{Select:{} query}:{
                rows=Selected(query);
                break;
            }
            default:
                throw Unsupported(insert,"この INSERT は、まだ変換できません。");
        }
        return $"{Window}.Insert({target},[{string.Join(",",columns.Select(static column=>CSharpNames.String(column.Name)))}],{rows})";

        void Unnamed(int count){
            if(columns.Length!=0){return;}
            columns=Unlisted(relation);
            if(count!=columns.Length){throw Unsupported(insert,"INSERT の列と値の数が違います。");}
        }
        string Selected(QueryExpression query){
            var ordered=query.OrderByClause is not null;
            var (bound,order,count,top)=ordered?this.binder.BindProcedureResult(query):(this.binder.Unify(this.binder.BindQuery(query,null),false),[],0,null);
            if(!ordered){count=bound.Items.Count;}
            Unnamed(count);
            if(count!=columns.Length){throw Unsupported(query,"INSERT の列と値の数が違います。");}
            if(!ordered){return this.Rows(bound,items=>items.Select((item,index)=>this.ForColumn(item,columns[index],query)));}
            // 番号は、並べた順に付く。列の型へ変換すると順が変わりうる値は、変換する前の値を後ろに足して並べる。
            var source=bound.Items.Select(static item=>item.Expression).ToArray();
            var changed=order.Select(static key=>key.Column).Distinct().Where(index=>index<count&&!ReferenceEquals(this.ForColumn(source[index],columns[index],query),source[index])).ToArray();
            IEnumerable<BoundExpression> Values(IReadOnlyList<BoundExpression> items)=>
                items.Select((item,index)=>index<count?this.ForColumn(item,columns[index],query):item).Concat(changed.Select(index=>items[index]));
            var keys=order.Select(key=>Array.IndexOf(changed,key.Column) is>=0 and var position?(source.Length+position,key.Descending):key).ToArray();
            return this.ResultSetOf([..Values(source).Select(static item=>("",item.Type))],this.Rows(bound,Values),keys,count,top)+".Rows";
        }
    }
    /// <summary>
    /// 計算した数や、数・日付として読む文字は、書き込む前に列の型へ変換する。入らないときのエラーが本物と同じになる。
    /// 文字と2進は、長すぎればエラーになるので、ここでは切らない。
    /// </summary>
    private BoundExpression ForColumn(BoundExpression value,CatalogColumn column,TSqlFragment at){
        var (source,target)=(value.Type,column.Type);
        if(IsLiteral(at)||SqlTypeRules.IsNull(source)||SqlTypeRules.IsString(target)||SqlTypeRules.IsBinary(target)){return value;}
        var needed=SqlTypeRules.IsString(source)
            ||SqlTypeRules.IsInteger(target)&&!(SqlTypeRules.IsInteger(source)&&SqlTypeRules.Precedence(source)<=SqlTypeRules.Precedence(target))
            ||SqlTypeRules.IsDecimal(target)&&(source.Name!=target.Name||source.Precision!=target.Precision||source.Scale!=target.Scale);
        return needed?this.binder.Convert(value,target,at):value;
    }
    private static bool IsLiteral(TSqlFragment value){
        while(value is ParenthesisExpression parenthesis){value=parenthesis.Expression;}
        return value is Literal or UnaryExpression{Expression:Literal};
    }
    // 表へ入れる行の中の値。NULL は、入れる列の型にする。
    private string RowValue(BoundExpression value,CatalogColumn column)=>CSharpEmitter.Typed(this.ColumnValue(value),CSharpEmitter.OutputType(SqlTypeRules.IsNull(value.Type)?column.Type:value.Type));
    private string ColumnValue(BoundExpression value)=>SqlTypeRules.IsNull(value.Type)?"null":this.emitter.VariableResult(value);

    // 書く表だけの文に書き直すか。FROM があるか、WITH の名前へ書くとき。
    private bool NeedsRewrite(UpdateDeleteSpecificationBase specification)=>specification.FromClause is not null
        ||specification.Target is NamedTableReference{SchemaObject:{} name}&&this.binder.NamedQuery(name)>=0;
    private string Update(UpdateStatement statement){
        var update=statement.UpdateSpecification;
        CheckWrite(update);
        if(IsWorkTable(UpdatedTable(update.Target,update.FromClause))){return this.UpdateWork(update);}
        // 相手の行を読む値は、副問い合わせの中で列の型へ変換する。変換した後の値が同じなら、相手の行が2つ以上でもよい。
        var joined=new Dictionary<ScalarExpression,ScalarExpression>(ReferenceEqualityComparer.Instance);
        if(this.NeedsRewrite(update)){
            if(update.OutputIntoClause is{} into){throw Unsupported(into,"FROM や WITH を使う UPDATE の OUTPUT は、まだ変換できません。");}
            var (table,items,where)=this.Rewriter().Rewrite(update);
            update=new(){Target=table,WhereClause=where};
            foreach(var (column,value,original) in items){
                update.SetClauses.Add(new AssignmentSetClause{Column=column,AssignmentKind=AssignmentKind.Equals,NewValue=value});
                joined.Add(value,original);
            }
        }
        var (relation,target)=this.WriteTarget(update.Target);
        var columns=new List<CatalogColumn>();
        var values=new List<ScalarExpression>();
        // 変数への代入。Column があれば、その列に入れた値を変数にも入れる。
        var reads=new List<(VariableReference Variable,ScalarExpression Value,CatalogColumn? Column)>();
        foreach(var clause in update.SetClauses){
            if(clause is not AssignmentSetClause assignment){throw Unsupported(clause,"UPDATE のこの代入は変換できません。");}
            if(assignment.NewValue is DefaultLiteral){throw Unsupported(clause,"DEFAULT を代入する UPDATE は、まだ変換できません。");}
            var value=Compound((ScalarExpression?)assignment.Column??assignment.Variable,assignment.AssignmentKind,assignment.NewValue,clause);
            CatalogColumn? column=null;
            if(assignment.Column is not null){
                columns.Add(column=Column(relation,assignment.Column,clause));
                values.Add(value);
            }
            if(assignment.Variable is{} variable){reads.Add((variable,value,column));}
        }
        if(columns.Count==0){throw Unsupported(update,"変数へ代入するだけの UPDATE は変換できません。SELECT で書いてください。");}
        var output=update.OutputIntoClause;
        this.CheckReads(update,reads,output);
        var outputColumns=Array.Empty<CatalogColumn>();
        CatalogRelation? outputTable=null;
        var outputTarget="";
        if(output is not null){
            (outputTable,outputTarget)=this.WriteTarget(output.IntoTable);
            if(ReferenceEquals(outputTable,relation)){throw Unsupported(output,"更新する表へ書き出す OUTPUT は変換できません。");}
            outputColumns=output.IntoTableColumns.Count==0?[..outputTable.Columns]:[..output.IntoTableColumns.Select(column=>Column(outputTable,column,column))];
            if(outputColumns.Length!=output.SelectColumns.Count){throw Unsupported(output,"OUTPUT の列と値の数が違います。");}
        }
        var outputs=(output?.SelectColumns??[]).Select(item=>item is SelectScalarExpression{Expression:{} value}?value:throw Unsupported(item,"OUTPUT の * は変換できません。")).ToArray();
        this.CheckRecursion(update);
        BoundSelect bound;
        this.binder.WrittenColumns=output is null?null:columns.Zip(values).ToDictionary(static item=>item.First.Name,static item=>(item.Second,item.First.Type),StringComparer.OrdinalIgnoreCase);
        try{bound=this.BindTarget(update.Target,update.WhereClause,[..values,..reads.Select(static item=>item.Value),..outputs]);}
        finally{this.binder.WrittenColumns=null;}
        for(var index=0;index<columns.Count;index++){
            var (value,column)=(bound.Items[index].Expression,columns[index]);
            if(joined.TryGetValue(values[index],out var original)&&!ReferenceEquals(original,values[index])&&value is BoundScalarSubquery{Query:var rows}){
                rows.SelectItems[0]=rows.Items[0] with{Expression=this.ForColumn(rows.Items[0].Expression,column,original)};
                Replace(index,new BoundScalarSubquery(rows,rows.Items[0].Expression.Type));
            }else{
                Replace(index,this.ForColumn(value,column,values[index]));
            }
        }
        // 列にも入れる変数は、変数だけの代入の後に決まる。途中で失敗したときに、どの変数が変わっているかに出る。
        var order=reads.Select(static (read,index)=>(read.Column,index)).OrderBy(static item=>item.Column is not null).Select(static item=>item.index).ToArray();
        for(var index=0;index<reads.Count;index++){
            var item=bound.Items[columns.Count+index].Expression;
            var type=this.Variable(reads[index].Variable.Name,reads[index].Variable).Type;
            if(reads[index].Column is{} column&&!SqlTypeRules.IsNull(item.Type)){item=this.binder.Convert(item,column.Type,reads[index].Value,explicitConversion:true);}
            if(IsText(item.Type,type)&&type.Length!=-1&&!(item.Type.Length<=type.Length&&item.Type.Length!=-1)){
                throw Unsupported(reads[index].Variable,$"UPDATE の中で、変数 {reads[index].Variable.Name} の長さを超えうる値を入れる形は変換できません。超えるとエラーになる動きが、ほかの代入と違います。");
            }
            Replace(columns.Count+index,SqlTypeRules.IsNull(item.Type)||IsText(item.Type,type)?item:this.binder.Convert(item,type,reads[index].Value,explicitConversion:true));
        }
        for(var index=0;index<outputs.Length;index++){
            var position=columns.Count+reads.Count+index;
            Replace(position,this.ForColumn(bound.Items[position].Expression,outputColumns[index],outputs[index]));
        }
        var (row,predicate,codes)=this.emitter.TargetRow(bound);
        for(var index=0;index<codes.Length;index++){if(SqlTypeRules.IsNull(bound.Items[index].Expression.Type)){codes[index]="null";}}
        var arguments=new List<string>{target,$"({relation.RowType} {row})=>{predicate}"};
        if(reads.Count!=0){
            arguments.Add($"{row}=>{{{string.Concat(order.Select(index=>{
                var read=reads[index];
                var variable=this.Variable(read.Variable.Name,read.Variable);
                var (code,type)=(codes[columns.Count+index],bound.Items[columns.Count+index].Expression.Type);
                return $"{variable.Name}={(IsText(type,variable.Type)&&(type.Name!=variable.Type.Name||type.Length!=variable.Type.Length)?Constrain(code,variable.Type)??code:code)};";
            }))}}}");
        }else if(output is not null){arguments.Add("null");}
        if(output is not null){
            arguments.Add($"({outputTarget},[{string.Join(",",outputColumns.Select(static column=>CSharpNames.String(column.Name)))}],{row}=>{CSharpEmitter.RowValue([..codes.Skip(columns.Count+reads.Count).Select((code,index)=>{
                var type=bound.Items[columns.Count+reads.Count+index].Expression.Type;
                return CSharpEmitter.Typed(code,CSharpEmitter.OutputType(SqlTypeRules.IsNull(type)?outputColumns[index].Type:type));
            })])})");
        }
        arguments.AddRange(columns.Select((column,index)=>$"(nameof({relation.RowType}.{column.CSharpName}),{row}=>{codes[index]})"));
        return $"{Window}.UpdateWhere({string.Join(",",arguments)})";

        void Replace(int index,BoundExpression value)=>bound.SelectItems[index]=bound.Items[index] with{Expression=value};
        static bool IsText(SqlTypeDescriptor source,SqlTypeDescriptor target)=>
            SqlTypeRules.IsString(source)&&SqlTypeRules.IsString(target)||SqlTypeRules.IsBinary(source)&&SqlTypeRules.IsBinary(target);
    }
    // 1行ごとに変わる変数を同じ文のほかの式が読むと、結果が行を読む順番で決まる。自分へ積み上げる形だけを許す。
    private void CheckReads(UpdateSpecification update,List<(VariableReference Variable,ScalarExpression Value,CatalogColumn? Column)> reads,OutputIntoClause? output){
        var assigned=reads.Select(static read=>read.Variable.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if(assigned.Count!=reads.Count){throw Unsupported(update,"同じ変数へ2回代入する UPDATE は変換できません。");}
        foreach(var clause in update.SetClauses.Cast<AssignmentSetClause>()){
            var names=References.In(clause.NewValue);
            if(clause.Column is null&&clause.Variable is{} own){names.Variables.Remove(own.Name);}
            Check(clause,names);
            // 列の値を変数や OUTPUT でも使うときは、値を2回計算する。呼ぶたびに変わる関数では値が食い違う。
            if(names.Random&&clause.Column is not null&&(clause.Variable is not null||output is not null)){throw Unsupported(clause,"NEWID() の値を、列と変数の両方へ入れる UPDATE は変換できません。");}
        }
        if(update.WhereClause is{} where){Check(where,References.In(where));}
        if(output is not null){Check(output,References.In(output));}

        void Check(TSqlFragment at,(HashSet<string> Variables,bool Random) names){
            if(names.Variables.Overlaps(assigned)){throw Unsupported(at,"UPDATE の中で代入する変数を、同じ文のほかの式が読む形は変換できません。");}
        }
    }
    private sealed class References:TSqlFragmentVisitor{
        private readonly HashSet<string> variables=new(StringComparer.OrdinalIgnoreCase);
        private bool random;
        internal static (HashSet<string> Variables,bool Random) In(TSqlFragment fragment){
            var visitor=new References();
            fragment.Accept(visitor);
            return(visitor.variables,visitor.random);
        }
        public override void Visit(VariableReference node)=>this.variables.Add(node.Name);
        public override void Visit(FunctionCall node)=>this.random|=node.FunctionName.Value.Equals("NEWID",StringComparison.OrdinalIgnoreCase);
    }
    private string Delete(DeleteStatement statement){
        var delete=statement.DeleteSpecification;
        CheckWrite(delete);
        if(IsWorkTable(UpdatedTable(delete.Target,delete.FromClause))){return this.DeleteWork(delete);}
        var (written,where)=(delete.Target,delete.WhereClause);
        if(this.NeedsRewrite(delete)){
            var rewritten=this.Rewriter().Rewrite(delete);
            (written,where)=(rewritten.Target,rewritten.Where);
        }
        var (relation,target)=this.WriteTarget(written);
        this.CheckRecursion(delete);
        var (row,predicate,_)=this.emitter.TargetRow(this.BindTarget(written,where,[]));
        return $"{Window}.DeleteWhere({target},({relation.RowType} {row})=>{predicate})";
    }
    private BoundSelect BindTarget(TableReference target,WhereClause? where,IEnumerable<ScalarExpression> values){
        var query=new QuerySpecification{FromClause=new(),WhereClause=where};
        query.FromClause.TableReferences.Add(target);
        foreach(var value in values){query.SelectElements.Add(new SelectScalarExpression{Expression=value});}
        return (BoundSelect)this.binder.BindQuery(query,null);
    }

    // ---- 手続きの呼び出し ----
    private void Execute(ExecuteStatement statement,Position position){
        if(statement is not{Options:var options,ExecuteSpecification:{LinkedServer:null,ExecuteContext:null,
            ExecutableEntity:ExecutableProcedureReference{AdHocDataSource:null,ProcedureReference:{ProcedureVariable:null,ProcedureReference:{Number:null,Name:{} name}}} call} specification}){
            throw Unsupported(statement,"文字列で組み立てた SQL の実行は変換できません。");
        }
        if(options.Any(static option=>option.OptionKind!=ExecuteOptionKind.Recompile)){throw Unsupported(statement,"EXECUTE の WITH は変換できません。");}
        if(name.ServerIdentifier is not null||name.DatabaseIdentifier is not null){throw Unsupported(statement,"別のデータベースの手続きの呼び出しは変換できません。");}
        var procedureName=name.BaseIdentifier.Value;
        if(procedureName.StartsWith("sp_",StringComparison.OrdinalIgnoreCase)||procedureName.StartsWith("xp_",StringComparison.OrdinalIgnoreCase)){
            throw Unsupported(statement,$"SQL Server に付属する手続き {procedureName} の呼び出しは変換できません。");
        }
        var arguments=new List<string>{CSharpNames.String(name.SchemaIdentifier?.Value??this.catalog.DefaultSchema),CSharpNames.String(procedureName)};
        var outputs=new StringBuilder();
        foreach(var argument in call.Parameters){
            if(argument.ParameterValue is DefaultLiteral){
                if(argument.Variable is null){throw Unsupported(argument,"名前を書かない DEFAULT の引数は変換できません。");}
                continue;
            }
            var value=argument.ParameterValue is IdentifierLiteral text?new StringLiteral{Value=text.Value}:argument.ParameterValue;
            if(value is VariableReference{Name:var passed}&&this.works.TryGetValue(passed,out var rows)){
                if(rows.Type is null){throw Unsupported(argument,$"表の型から作っていない表の変数 {passed} は、手続きへ渡せません。");}
                arguments.Add($"({(argument.Variable is null?"null":CSharpNames.String(argument.Variable.Name))},{rows.Rows})");
                continue;
            }
            var position0=(arguments.Count-2).ToString(CultureInfo.InvariantCulture);
            arguments.Add($"({(argument.Variable is null?"null":CSharpNames.String(argument.Variable.Name))},{this.ColumnValue(this.binder.BindScalar(value,this.scope,aggregateAllowed:false))})");
            if(argument.IsOutput){
                if(value is not VariableReference variable){throw Unsupported(argument,"OUTPUT の引数には変数を書いてください。");}
                var target=this.Variable(variable.Name,argument);
                var output=$"{Window}.Output<{CSharpEmitter.OutputType(target.Type).TrimEnd('?')}{(IsReference(target.Type)?"":"?")}>({position0}";
                var received=target.Type.Name=="decimal"?string.Create(CultureInfo.InvariantCulture,$"{output},{target.Type.Precision??18},{target.Type.Scale??0})"):Constrain(output+")",target.Type)??output+")";
                outputs.Append(target.Name).Append('=').Append(received).Append(';');
            }
        }
        var text2=$"{Window}.Execute({string.Join(",",arguments)});";
        if(specification.Variable is{} status){text2=$"{this.Variable(status.Name,statement).Name}={text2}";}
        this.Line(text2+outputs);

        static bool IsReference(SqlTypeDescriptor type)=>SqlTypeRules.IsString(type)||SqlTypeRules.IsBinary(type);
    }

    /// <summary>手続きの全体で、何を読むかを先に調べる。</summary>
    private sealed class Usage:TSqlFragmentVisitor{
        internal bool ReadsStatementState{get;private set;}
        /// <summary>CATCH の中で、エラーの行番号が結果に出うるか。</summary>
        internal bool ObservesLines{get;private set;}
        internal bool LockHints{get;private set;}
        internal bool UnorderedCursor{get;private set;}
        internal (TSqlFragment At,string Message)? Problem{get;private set;}
        internal string Schema{get;init;}="dbo";
        /// <summary>TRY の中から呼ぶ手続きと、呼ぶ手続きの全部。</summary>
        internal HashSet<(string,string)> ProtectedCalls{get;}=[];
        internal HashSet<(string,string)> Calls{get;}=[];
        private int catches;
        private int tries;

        internal static bool ReadsState(TSqlFragment fragment){
            var usage=new Usage();
            fragment.Accept(usage);
            return usage.ReadsStatementState;
        }
        public override void ExplicitVisit(TryCatchStatement node){
            this.tries++;
            node.TryStatements?.Accept(this);
            this.tries--;
            this.catches++;
            node.CatchStatements?.Accept(this);
            this.catches--;
        }
        public override void Visit(GlobalVariableExpression node){
            if(node.Name.Equals("@@ROWCOUNT",StringComparison.OrdinalIgnoreCase)||node.Name.Equals("@@ERROR",StringComparison.OrdinalIgnoreCase)){this.ReadsStatementState=true;}
        }
        public override void Visit(FunctionCall node){
            if(node.CallTarget is null&&node.FunctionName.Value.Equals("ERROR_LINE",StringComparison.OrdinalIgnoreCase)){this.ObservesLines=true;}
        }
        public override void Visit(DeclareCursorStatement node)=>this.UnorderedCursor|=node.CursorDefinition.Select.QueryExpression.OrderByClause is null;
        // 呼んだ先の手続きが ERROR_LINE() を読むかもしれない。
        public override void Visit(ExecuteStatement node){
            if(this.catches>0){this.ObservesLines=true;}
            if(node.ExecuteSpecification?.ExecutableEntity is ExecutableProcedureReference{ProcedureReference.ProcedureReference.Name:{} name}){
                var called=((name.SchemaIdentifier?.Value??this.Schema).ToUpperInvariant(),name.BaseIdentifier.Value.ToUpperInvariant());
                this.Calls.Add(called);
                if(this.tries>0){this.ProtectedCalls.Add(called);}
            }
        }
        public override void Visit(ThrowStatement node){if(node.ErrorNumber is null){this.ObservesLines=true;}}
        public override void Visit(TableHint node){
            if(node.HintKind==TableHintKind.ReadPast){this.Problem??=(node,"READPAST は読む行が変わるため変換できません。");}
            else if(node.HintKind is TableHintKind.NoLock or TableHintKind.ReadUncommitted or TableHintKind.UpdLock or TableHintKind.HoldLock or TableHintKind.Rowlock
                or TableHintKind.PagLock or TableHintKind.TabLock or TableHintKind.TabLockX or TableHintKind.XLock or TableHintKind.Serializable
                or TableHintKind.RepeatableRead or TableHintKind.ReadCommitted or TableHintKind.ReadCommittedLock or TableHintKind.Snapshot or TableHintKind.NoWait){this.LockHints=true;}
            else if(node.HintKind is not(TableHintKind.Index or TableHintKind.ForceSeek or TableHintKind.ForceScan or TableHintKind.NoExpand)){
                this.Problem??=(node,$"表の指定 {node.HintKind} は変換できません。");
            }
        }
    }

    /// <summary>
    /// SQL Server は、TRY の外の文がエラーになっても次の文へ進む。C# はそこで止まる。
    /// エラーが起きうる文の後に、まだ実行される文があるかを、文の並びをたどって調べる。
    /// </summary>
    private sealed class ErrorFlow(IReadOnlyDictionary<string,SqlDataTypeOption> types){
        // ここへ来るまでに、次の文へ進むエラーが起きうるか。
        private bool failed;
        // BREAK と CONTINUE で、繰り返しの終わりか先頭へ移る流れでは、エラーが起きうるか。
        private bool escaped;
        private bool stopOnError;
        // 取引があることを IF で確かめた後か。このときの COMMIT と ROLLBACK は、取引が無いという失敗をしない。
        private bool transactionChecked;
        internal bool Continues{get;private set;}
        internal bool QuietComputation{get;private set;}

        /// <summary>並びをたどる。後ろの文が実行されない並びなら true。</summary>
        internal bool Block(IEnumerable<TSqlStatement> statements,bool guarded){
            foreach(var statement in statements){
                if(this.Statement(statement,guarded)){return true;}
            }
            return false;
        }
        private bool Statement(TSqlStatement statement,bool guarded){
            switch(statement){
                // ATOMIC の中のエラーは、いつも手続きを終わらせる。
                case BeginEndAtomicBlockStatement block:return this.Block(block.StatementList.Statements,guarded:true);
                case BeginEndBlockStatement block:return this.Block(block.StatementList.Statements,guarded);
                case IfStatement branch:{
                    var before=this.failed;
                    var stopBefore=this.stopOnError;
                    var checkedBefore=this.transactionChecked;
                    var state=new TransactionState();
                    branch.Predicate.Accept(state);
                    this.transactionChecked|=state.Found;
                    var thenEnds=this.Statement(branch.ThenStatement,guarded);
                    this.transactionChecked=checkedBefore;
                    var thenFailed=this.failed;
                    var thenStops=this.stopOnError;
                    (this.failed,this.stopOnError)=(before,stopBefore);
                    // 条件が失敗すると、中の文は実行されず、ELSE か次の文へ進む。
                    this.Run(branch.Predicate,guarded);
                    var elseEnds=branch.ElseStatement is{} other&&this.Statement(other,guarded);
                    this.failed|=thenFailed;
                    // 片方の枝だけで変えた設定は、後ろの文に効くとは限らない。
                    this.stopOnError=(thenEnds||thenStops)&&(elseEnds||this.stopOnError);
                    return thenEnds&&elseEnds;
                }
                case WhileStatement loop:{
                    var outer=this.escaped;
                    this.escaped=false;
                    var stopBefore=this.stopOnError;
                    var exits=false;
                    // 最後の文から先頭へ戻る流れもあるので、2回たどる。
                    for(var pass=0;pass<2;pass++){
                        var head=this.failed;
                        // 条件が失敗すると、中の文は実行されず、繰り返しの次の文へ進む。
                        this.Run(loop.Predicate,guarded);
                        exits|=this.failed;
                        this.failed=head;
                        this.Statement(loop.Statement,guarded);
                        this.failed|=head||this.escaped;
                    }
                    this.failed|=exits;
                    // 1回も繰り返さないこともあるので、中で変えた設定は、後ろの文に効くとは限らない。
                    this.stopOnError&=stopBefore;
                    this.escaped=outer;
                    return false;
                }
                case TryCatchStatement block:{
                    var before=this.failed;
                    var ends=this.Block(block.TryStatements?.Statements??[],guarded:true);
                    (before,this.failed)=(this.failed,before);
                    ends&=this.Block(block.CatchStatements?.Statements??[],guarded);
                    this.failed|=before;
                    return ends;
                }
                case BreakStatement or ContinueStatement:
                    this.escaped|=this.failed;
                    this.failed=false;
                    return true;
                // 終わるだけの文は、エラーの後に実行されても、呼び出し側へはどちらもエラーが届く。
                case ReturnStatement:
                    this.failed=false;
                    return true;
            }
            // 設定と、値を入れない宣言だけなら、エラーの後に実行されても結果は変わらない。
            this.Continues|=this.failed&&statement is not PredicateSetStatement
                &&!(statement is DeclareVariableStatement declared&&declared.Declarations.All(static item=>item.Value is null));
            switch(statement){
                case CommitTransactionStatement or RollbackTransactionStatement when this.transactionChecked:return false;
                case ThrowStatement:
                    this.failed=false;
                    return true;
                case PredicateSetStatement{Options:SetOptions.XactAbort} setting:
                    this.stopOnError=setting.IsOn;
                    return false;
                case PredicateSetStatement{Options:SetOptions.AnsiWarnings,IsOn:false}:
                    this.QuietComputation=true;
                    return false;
                // RAISERROR は XACT_ABORT が ON でも次の文へ進む。重さが 10 以下なら、通知だけでエラーにならない。
                case RaiseErrorStatement raise:
                    this.failed|=!guarded&&!(raise.SecondParameter is IntegerLiteral severity&&int.TryParse(severity.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var level)&&level<=10);
                    return false;
                default:
                    this.Run(statement,guarded);
                    return false;
            }
        }
        private void Run(TSqlFragment fragment,bool guarded){
            if(guarded||this.stopOnError||this.failed){return;}
            var risk=new Risk(types);
            fragment.Accept(risk);
            this.failed=risk.Found;
        }

        // 実行中にエラーが起きうる形。値を読むだけの式と、失敗しない関数は数えない。
        // 取引が無いときの SAVE TRANSACTION は手続きを終わらせるので、これも数えない。
        private sealed class Risk(IReadOnlyDictionary<string,SqlDataTypeOption> types):TSqlFragmentVisitor{
            private static readonly HashSet<string> safe=new(StringComparer.OrdinalIgnoreCase){
                "GETDATE","GETUTCDATE","SYSDATETIME","SYSUTCDATETIME","SYSDATETIMEOFFSET","NEWID","ISNULL","LEN","DATALENGTH","UPPER","LOWER","LTRIM","RTRIM",
                "ERROR_NUMBER","ERROR_SEVERITY","ERROR_STATE","ERROR_LINE","ERROR_PROCEDURE","ERROR_MESSAGE","XACT_STATE","SCOPE_IDENTITY","OBJECT_NAME","DB_NAME"
            };
            internal bool Found{get;private set;}
            public override void Visit(InsertStatement node)=>this.Found=true;
            public override void Visit(UpdateStatement node)=>this.Found=true;
            public override void Visit(DeleteStatement node)=>this.Found=true;
            public override void Visit(MergeStatement node)=>this.Found=true;
            public override void Visit(ExecuteStatement node)=>this.Found=true;
            public override void Visit(CommitTransactionStatement node)=>this.Found=true;
            public override void Visit(RollbackTransactionStatement node)=>this.Found=true;
            public override void Visit(FromClause node)=>this.Found=true;
            public override void Visit(BinaryExpression node)=>this.Found|=!this.IsText(node);
            public override void Visit(SetVariableStatement node)=>this.Found|=this.Computes(node.AssignmentKind,node.Variable,node.Expression);
            public override void Visit(SelectSetVariable node)=>this.Found|=this.Computes(node.AssignmentKind,node.Variable,node.Expression);
            public override void Visit(CastCall node)=>this.Found|=!this.Fits(node.DataType,node.Parameter);
            public override void Visit(ConvertCall node)=>this.Found|=!this.Fits(node.DataType,node.Parameter);
            public override void Visit(ParseCall node)=>this.Found=true;
            public override void Visit(LeftFunctionCall node)=>this.Found=true;
            public override void Visit(RightFunctionCall node)=>this.Found=true;
            public override void Visit(NextValueForExpression node)=>this.Found=true;
            public override void Visit(FunctionCall node)=>this.Found|=node.CallTarget is not null||!safe.Contains(node.FunctionName.Value);

            // += などの代入は、変数との計算を含む。
            private bool Computes(AssignmentKind kind,VariableReference variable,ScalarExpression? value)=>
                kind!=AssignmentKind.Equals&&!(kind is AssignmentKind.AddEquals or AssignmentKind.ConcatEquals&&this.IsText(variable)&&this.IsText(value));
            // 文字どうしの連結は失敗しない。数が混じると、文字を数に変換しようとして失敗しうる。
            private bool IsText(ScalarExpression? value)=>value switch{
                StringLiteral=>true,
                ParenthesisExpression inner=>this.IsText(inner.Expression),
                BinaryExpression{BinaryExpressionType:BinaryExpressionType.Add} sum=>this.IsText(sum.FirstExpression)&&this.IsText(sum.SecondExpression),
                CastCall cast=>IsTextType(cast.DataType),
                ConvertCall convert=>IsTextType(convert.DataType),
                VariableReference variable=>types.TryGetValue(variable.Name,out var type)&&IsTextOption(type),
                FunctionCall{FunctionName.Value:var name} call=>name.ToUpperInvariant() switch{
                    "ERROR_MESSAGE" or "ERROR_PROCEDURE"=>true,
                    "ISNULL"=>call.Parameters.All(this.IsText),
                    _=>false
                },
                _=>false
            };
            // 文字から文字への変換は切り詰めるだけ。整数は char と varchar なら収まらなくても * になり、nchar と nvarchar なら幅が足りないと失敗する。
            private bool Fits(DataTypeReference target,ScalarExpression value)=>IsTextType(target)&&(this.IsText(value)
                ||this.IsInteger(value)&&(target is SqlDataTypeReference{SqlDataTypeOption:SqlDataTypeOption.Char or SqlDataTypeOption.VarChar}
                    ||target is SqlDataTypeReference{Parameters:[] or [MaxLiteral]}
                    ||target is SqlDataTypeReference{Parameters:[IntegerLiteral length]}&&int.TryParse(length.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var width)&&width>=11));
            private bool IsInteger(ScalarExpression value)=>value switch{
                VariableReference variable=>types.TryGetValue(variable.Name,out var type)&&type is SqlDataTypeOption.Int or SqlDataTypeOption.SmallInt or SqlDataTypeOption.TinyInt,
                FunctionCall{FunctionName.Value:var name}=>name.ToUpperInvariant() is "ERROR_NUMBER" or "ERROR_SEVERITY" or "ERROR_STATE" or "ERROR_LINE",
                _=>false
            };
            private static bool IsTextType(DataTypeReference type)=>type is SqlDataTypeReference{SqlDataTypeOption:var option}&&IsTextOption(option);
            private static bool IsTextOption(SqlDataTypeOption option)=>
                option is SqlDataTypeOption.Char or SqlDataTypeOption.VarChar or SqlDataTypeOption.NChar or SqlDataTypeOption.NVarChar;
        }
        private sealed class TransactionState:TSqlFragmentVisitor{
            internal bool Found{get;private set;}
            public override void Visit(GlobalVariableExpression node)=>this.Found|=node.Name.Equals("@@TRANCOUNT",StringComparison.OrdinalIgnoreCase);
            public override void Visit(FunctionCall node)=>this.Found|=node.FunctionName.Value.Equals("XACT_STATE",StringComparison.OrdinalIgnoreCase);
        }
    }
    // 引数と変数の、組み込みの型。
    private sealed class VariableTypes:TSqlFragmentVisitor{
        internal Dictionary<string,SqlDataTypeOption> Found{get;}=new(StringComparer.OrdinalIgnoreCase);
        // 引数も、この型から派生した形で来る。
        public override void Visit(DeclareVariableElement node){
            if(node.DataType is SqlDataTypeReference type){this.Found[node.VariableName.Value]=type.SqlDataTypeOption;}
        }
        public override void Visit(ProcedureParameter node)=>this.Visit((DeclareVariableElement)node);
    }
}
