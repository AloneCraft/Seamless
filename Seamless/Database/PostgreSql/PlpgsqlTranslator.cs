using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlTranslation;
using Pg=PgSqlParser;

namespace Seamless.Database.PostgreSql;

/// <summary>
/// PL/pgSQL の関数と手続き、LANGUAGE sql の手続きを、文を1つずつ C# へ訳す。
/// 手続きは、PostgreSQL と同じく全体を1つの取引にする。途中でエラーになれば、何も残らない。
/// </summary>
internal sealed partial class PlpgsqlTranslator{
    private const string Support="global::Seamless.Database.PostgreSql.PlpgsqlFunctions.",Temporal="global::Seamless.Database.SqlServer.Functions.SqlTemporal.";
    private const string Projection="global::Seamless.Database.SqlServer.Functions.SqlProjection.ProjectRows";
    private const string Reader="q",Window="sql",Rows="result",Found="found",CountName="rowCount",Now="now";

    /// <summary>1つの値を持つ C# の変数。</summary>
    private sealed record Field(string Name,PgType Type,string Code);
    /// <summary>record に入れた行の形。形が違えば、別の C# の変数に入れる。</summary>
    private sealed class Shape(Field[] fields,string flag){
        internal Field[] Fields=>fields;
        internal string Flag=>flag;
        internal bool IsFlagUsed{get;set;}
        internal int Reads{get;set;}
    }
    /// <summary>PL/pgSQL の変数。Value があれば1つの値、無ければ行。</summary>
    private sealed class Variable(string name,Field? value){
        internal string Name=>name;
        internal Field? Value=>value;
        internal bool IsConstant{get;init;}
        internal bool IsNotNull{get;init;}
        /// <summary>表の行の形に決まっている変数。</summary>
        internal Shape? Row{get;init;}
        internal List<Shape> Shapes{get;}=[];
    }
    /// <summary>名前の見える範囲。</summary>
    private sealed record Level(string? Label,Dictionary<string,Variable> Variables);
    /// <summary>ある所での record の中身。IsMixed なら、通った道によって形が違う。</summary>
    private readonly record struct Content(Shape? Shape,bool IsAssigned,bool IsMixed);
    /// <summary>EXIT と CONTINUE の行き先。</summary>
    private sealed class Target(string? label,bool isLoop,int regions){
        internal string? Label=>label;
        internal bool IsLoop=>isLoop;
        internal int Regions=>regions;
        internal bool IsLeft{get;set;}
        internal string? ExitName{get;set;}
        internal string? NextName{get;set;}
        internal List<ImmutableDictionary<Variable,Content>> Exits{get;}=[];
        internal List<ImmutableDictionary<Variable,Content>> Nexts{get;}=[];
    }

    private readonly RoutineCatalog routine;
    private readonly TranslationCatalog catalog;
    private readonly DatabaseCatalog? database;
    private readonly PgRoutineHeader header;
    private readonly PlpgsqlSyntax syntax;
    private readonly PlBlock body;
    private readonly bool isProcedure;
    private readonly string? rowType;
    private readonly DatabaseType[] rowTypes=[];
    private readonly CSharpEmitter emitter;
    private readonly HashSet<string> reservedNames=new(StringComparer.Ordinal),taken=new(StringComparer.Ordinal);
    private readonly List<Level> levels=[];
    private readonly List<Target> targets=[];
    private readonly StringBuilder code=new(),hoisted=new();
    private readonly List<(string Parameter,Variable Local)> outputs=[];
    private readonly List<List<ImmutableDictionary<Variable,Content>>> watchers=[];
    private readonly Dictionary<string,PgValue> temporaries=new(StringComparer.Ordinal);
    private ImmutableDictionary<Variable,Content> contents=ImmutableDictionary<Variable,Content>.Empty;
    private readonly bool usesFound,usesCount,usesClock,writes;
    private readonly HashSet<(string Schema,string Name)> refused=[];
    /// <summary>呼ぶ手続き。</summary>
    internal HashSet<(string Schema,string Name)> Calls{get;}=[];
    /// <summary>取引を自分で終わらせるか。</summary>
    internal bool EndsTransaction{get;}
    internal bool UsesClock=>this.usesClock;
    // EXCEPTION の区間の深さと、その処理の中の深さ。
    private int regions,handlers,loops;
    private int indent=1;

    private PlpgsqlTranslator(RoutineCatalog routine,TranslationCatalog catalog,DatabaseCatalog? database,PgRoutineHeader header,string? rowType,DatabaseType[] rowTypes){
        this.routine=routine;
        this.catalog=catalog;
        this.database=database;
        this.header=header;
        this.rowType=rowType;
        this.rowTypes=rowTypes;
        this.isProcedure=routine.Kind==RoutineKind.StoredProcedure;
        this.syntax=new(header.Body);
        this.body=header.Language=="sql"?this.syntax.Statements():this.syntax.Body();
        var statements=All(this.body).ToArray();
        this.writes=statements.Any(static statement=>statement is PlEndTransaction||IsWrite(statement));
        this.EndsTransaction=statements.Any(static statement=>statement is PlEndTransaction);
        this.usesFound=header.Language!="sql"&&this.syntax.Uses(Found);
        this.usesCount=statements.Any(static statement=>statement is PlDiagnostics);
        this.usesClock=this.isProcedure&&(this.syntax.Uses("now")||this.syntax.Uses("current_timestamp")||this.syntax.Uses("localtimestamp")||this.syntax.Uses("current_date")||this.syntax.Uses("transaction_timestamp"));
        this.taken.UnionWith([Reader,Window,Rows,Found,CountName,Now]);
        this.reservedNames.UnionWith(this.taken);
        this.reservedNames.UnionWith(this.syntax.Words);
        this.emitter=new(tableRoutine:rowType is not null){ReservedNames=this.reservedNames,TextRules=catalog.TextRules};
    }
    private static IEnumerable<PlStatement> All(PlStatement statement)=>new[]{statement}.Concat(Children(statement).SelectMany(All));
    private static IEnumerable<PlStatement> Children(PlStatement statement)=>statement switch{
        PlBlock block=>block.Body.Concat(block.Handlers.SelectMany(static handler=>handler.Body)),
        PlIf branch=>branch.Branches.SelectMany(static item=>item.Body).Concat(branch.Otherwise??[]),
        PlCase choice=>choice.Branches.SelectMany(static item=>item.Body).Concat(choice.Otherwise??[]),
        PlLoop loop=>loop.Body,
        PlForRange loop=>loop.Body,
        PlForRows loop=>loop.Body,
        _=>[]
    };

    /// <summary>1つの値を返す関数。</summary>
    internal static TranslatedScalarFunction Scalar(RoutineCatalog routine,TranslationCatalog catalog,PgRoutineHeader header){
        var translator=new PlpgsqlTranslator(routine,catalog,null,header,null,[]);
        translator.DeclareFunction(CSharpDatabaseGenerator.RoutineParameterNames(routine,hasReceiver:true),"return null;");
        if(!translator.Block(translator.body)){translator.Line($"throw {Support}MissingReturn();");}
        return new(translator.Finish(),null,false);
    }
    /// <summary>行を返す関数。</summary>
    internal static TranslatedTableFunction Table(RoutineCatalog routine,IReadOnlyList<ColumnCatalog> columns,TranslationCatalog catalog,PgRoutineHeader header,IReadOnlyDictionary<string,string> names,string rowType){
        var translator=new PlpgsqlTranslator(routine,catalog,null,header,rowType,[..columns.Select(static column=>column.Type)]);
        translator.DeclareFunction(names,$"return {Projection}(global::System.Linq.Enumerable.Empty<{rowType}>(),static row=>row);");
        // RETURNS TABLE の列は、本体の中では変数になる。
        if(header.Function.Parameters.Any(static parameter=>parameter.FunctionParameter.Mode==Pg.FunctionParameterMode.FuncParamTable)){
            foreach(var column in columns){translator.DeclareVariable(column.Name,translator.TypeOf(column.Type,column.Name),"null");}
        }
        translator.Line($"var {Rows}=new global::System.Collections.Generic.List<{rowType}>();");
        if(!translator.Block(translator.body)){translator.Line(ReturnRows);}
        return new(translator.Finish(),null){HasStatements=true};
    }
    private const string ReturnRows=$"return {Projection}({Rows},static row=>row);";
    /// <summary>手続き。</summary>
    /// <param name="refused">訳せないと分かっている手続き。呼ぶ側も訳せない。</param>
    internal static (TranslatedProcedure Result,PlpgsqlTranslator Translator) Procedure(RoutineCatalog routine,TranslationCatalog catalog,DatabaseCatalog database,PgRoutineHeader header,
        IReadOnlyDictionary<string,string> names,IReadOnlySet<(string Schema,string Name)> refused){
        if(header.IsOwner){throw new TranslationUnsupportedException("PGP010","作った利用者の権限で動く SECURITY DEFINER の手続きは、変換できません。",1,1);}
        var translator=new PlpgsqlTranslator(routine,catalog,database,header,null,[]);
        translator.refused.UnionWith(refused);
        var parameters=translator.DeclareProcedure(names);
        if(!translator.Block(translator.body)){translator.Leave();}
        return(new(parameters,"{\n"+translator.Finish()+"}",false),translator);
    }
    private string Finish(){
        var text=this.hoisted.ToString()+this.code;
        foreach(var variable in this.records){
            var used=variable.Shapes.Where(static shape=>shape.IsFlagUsed).ToArray();
            text=text.Replace(Reset(variable),string.Concat(used.Select(static shape=>shape.Flag+"=false;")),StringComparison.Ordinal);
            // 使わない印は書かない。
            foreach(var shape in variable.Shapes.Where(static shape=>!shape.IsFlagUsed)){
                text=string.Join('\n',text.Split('\n').Where(line=>line.Trim() is var trimmed&&trimmed!=shape.Flag+"=true;"&&trimmed!=$"var {shape.Flag}=false;"));
            }
        }
        return string.Join('\n',text.Split('\n').Where(static line=>line.Trim().Length>0))+"\n";
    }

    // ---- 名前と変数 ----
    private readonly List<Variable> records=[];
    // 宣言の所で、行が入っている印を下ろす文の仮の印。どの印を使うかは、全部を訳した後に決まる。
    private string Reset(Variable variable)=>$"\u0001{this.records.IndexOf(variable)}\u0001";
    private string Local(string name){
        var candidate=CSharpNames.Identifier(name);
        for(var number=2;!this.taken.Add(candidate.TrimStart('@'));number++){candidate=CSharpNames.Identifier(name).TrimStart('@')+"_"+number.ToString(CultureInfo.InvariantCulture);}
        this.reservedNames.Add(candidate.TrimStart('@'));
        return candidate;
    }
    private static string Read(string name,PgType type)=>type.Name=="date"?$"{Temporal}FromDateOnly({name})":name;
    private static string TypeName(PgType type)=>CSharpEmitter.OutputType(type.Descriptor);
    private PgType TypeOf(DatabaseType type,string name){
        var descriptor=SqlServerRoutineCompiler.ExpressionType(type with{RuntimeType=null},this.catalog.DatabaseCollation);
        return IsCoarse(descriptor)?throw this.Unsupported(0,$"{name} の型は、秒の小数の桁が6桁より少ないため、同じ丸め方にできません。")
            :PgType.Of(descriptor)??throw this.Unsupported(0,$"{name} の型は、式の中で使えません。");
    }
    // 秒の小数を6桁より少なく決めた型。
    private static bool IsCoarse(SqlTypeDescriptor type)=>type.Name is "time" or "datetime2" or "datetimeoffset"&&type.Scale is <6;
    private Variable DeclareVariable(string name,PgType type,string value,bool isConstant=false,bool isNotNull=false){
        var local=this.Local(name);
        this.Line($"{TypeName(type)} {local}={value};");
        return this.Define(name,new(name,new(name,type,local)){IsConstant=isConstant,IsNotNull=isNotNull});
    }
    private Variable Define(string name,Variable variable){
        // 同じ名前の前の範囲の変数は、隠れる。
        this.levels[^1].Variables[name]=variable;
        return variable;
    }
    private void DeclareFunction(IReadOnlyDictionary<string,string> names,string skip){
        this.levels.Add(new(this.routine.Name,new(StringComparer.Ordinal)));
        if(this.header.IsStrict&&this.routine.Parameters.Count>0){this.Line($"if({string.Join("||",this.routine.Parameters.Select(parameter=>names[parameter.Name]+" is null"))}){{{skip}}}");}
        var assigned=All(this.body).SelectMany(Assigned).Select(static target=>target[^1]).ToHashSet(StringComparer.Ordinal);
        foreach(var (parameter,index) in this.routine.Parameters.OrderBy(static parameter=>parameter.Ordinal).Select(static (parameter,index)=>(parameter,index))){
            var name=parameter.Name[1..];
            var position="$"+(index+1).ToString(CultureInfo.InvariantCulture);
            var type=this.TypeOf(parameter.Type,name);
            var source=names[parameter.Name];
            this.Reserve(source);
            Variable variable;
            // 引数へ代入するときだけ、変数へ写す。
            if(assigned.Contains(name)||assigned.Contains(position)){
                variable=this.DeclareVariable(name,type,$"({TypeName(type)}){source}");
            }else{
                variable=this.Define(name,new(name,new(name,type,$"(({TypeName(type)}){source})")));
            }
            this.levels[^1].Variables.TryAdd(position,variable);
        }
        this.DeclareState();
    }
    private void Reserve(string name){
        this.taken.Add(name.TrimStart('@'));
        this.reservedNames.Add(name.TrimStart('@'));
    }
    // 文の結果を持つ変数。使う本体だけに書く。
    private void DeclareState(){
        if(this.usesFound){
            this.Line($"bool? {Found}=false;");
            this.levels[^1].Variables.TryAdd(Found,new(Found,new(Found,PgType.Bool,Found)));
        }
        if(this.usesCount){this.Line($"var {CountName}=0;");}
    }
    private static IEnumerable<string[]> Assigned(PlStatement statement)=>statement switch{
        PlAssign assign=>[assign.Target],
        PlSql{Targets:{} targets}=>targets,
        PlSql{Kind:"call"}=>[],
        PlForRows loop=>loop.Targets,
        PlDiagnostics diagnostics=>diagnostics.Items.Select(static item=>item.Target),
        _=>[]
    };
    private string DeclareProcedure(IReadOnlyDictionary<string,string> names){
        this.levels.Add(new(this.routine.Name,new(StringComparer.Ordinal)));
        this.Line($"{Window}.SuppressRowCountNotification();");
        this.Line($"{Window}.StopOnError=true;");
        var declarations=new List<string>();
        var parameters=this.routine.Parameters.OrderBy(static parameter=>parameter.Ordinal).ToArray();
        foreach(var parameter in parameters){this.Reserve(names[parameter.Name]);}
        for(var index=0;index<parameters.Length;index++){
            var parameter=parameters[index];
            var name=parameter.Name[1..];
            var type=this.TypeOf(parameter.Type,name);
            var source=names[parameter.Name];
            Variable variable;
            if(parameter.IsOutput){
                // 参照渡しの引数は、式の中の小さな関数から使えない。変数へ写し、終わりに戻す。
                declarations.Add($"ref {TypeName(type)} {source}");
                var given=this.header.Function.Parameters[index].FunctionParameter.Mode!=Pg.FunctionParameterMode.FuncParamOut;
                variable=this.DeclareVariable(name,type,given?source:"null");
                this.outputs.Add((source,variable));
            }else{
                declarations.Add($"{TypeName(type)} {source}");
                variable=this.Define(name,new(name,new(name,type,source)));
            }
            this.levels[^1].Variables.TryAdd("$"+(index+1).ToString(CultureInfo.InvariantCulture),variable);
        }
        this.DeclareState();
        if(this.writes){this.Line($"{Window}.BeginTransaction();");}
        if(this.usesClock){this.Line($"var {this.ReadClock()}");}
        return string.Join(",",declarations);
    }
    // 取引の始まりの日時。PostgreSQL と同じ6桁にする。
    // DB を読む途中の行は、部品へ渡せない(公開の時の検査 SDB010)。先に読み終える。
    private static string Fetched(string rows)=>$"global::System.Linq.Enumerable.ToArray({rows})";
    private static string Taken(string rows,int count)=>Fetched($"global::System.Linq.Enumerable.Take({rows},{count})");
    private string ReadClock()=>$"{Now}={Support}Now();";
    // 手続きを終える。
    private void Leave(){
        if(this.writes){this.Line($"{Window}.CommitTransaction();");}
        foreach(var (parameter,local) in this.outputs){this.Line($"{parameter}={local.Value!.Code};");}
        this.Line("return 0;");
    }

    // ---- 名前の表 ----
    private PgValue Value(Variable owner,Field field,bool isAssigned=true,string? flag=null){
        var source=isAssigned?field.Code:$"{Support}Read({flag},{CSharpNames.String(owner.Name)},{field.Code})";
        return new(new BoundLiteral(Read(source,field.Type),field.Type.Descriptor),field.Type);
    }
    // いま見える名前の全部。内側の範囲の名前が、外側の同じ名前を隠す。
    private (Dictionary<string,PgValue> Values,Dictionary<string,string> Unreadable) Names(){
        var values=new Dictionary<string,PgValue>(this.temporaries,StringComparer.Ordinal);
        var unreadable=new Dictionary<string,string>(StringComparer.Ordinal){
            ["sqlerrm"]="エラーの文 SQLERRM は、製品ごとに違うため、変換できません。",["sqlstate"]="エラーの番号 SQLSTATE は、製品ごとに違うため、変換できません。"
        };
        foreach(var level in this.levels){
            if(level.Label is{} label){
                foreach(var (name,variable) in level.Variables){Add(label+"\0"+name,variable,false);}
            }
            foreach(var (name,variable) in level.Variables){Add(name,variable,true);}
        }
        return(values,unreadable);

        void Add(string name,Variable variable,bool hides){
            if(hides){
                foreach(var hidden in values.Keys.Where(key=>key.StartsWith(name+"\0",StringComparison.Ordinal)).ToArray()){values.Remove(hidden);}
                values.Remove(name);
                unreadable.Remove(name);
            }
            if(variable.Value is{} single){
                values[name]=this.Value(variable,single);
                return;
            }
            var content=variable.Row is{} row?new(row,true,false):this.contents.GetValueOrDefault(variable);
            if(content.Shape is not{} shape||content.IsMixed){
                unreadable[name]=content.IsMixed?$"変数 {variable.Name} には、通った道によって違う形の行が入っています。":$"変数 {variable.Name} には、まだ行が入っていません。";
                return;
            }
            unreadable[name]=$"変数 {variable.Name} の行に、その名前の列がないか、行の全体を値として使っています。";
            foreach(var field in shape.Fields){
                // 同じ名前の列が2つあれば、先の列になる。
                values.TryAdd(name+"\0"+field.Name,this.Value(variable,field,content.IsAssigned,shape.Flag));
            }
        }
    }
    private PgBinder Binder(PgSyntax text,bool keepsOrder=false){
        var (values,unreadable)=this.Names();
        return new(this.catalog,text){
            Parameters=values,Unreadable=unreadable,Conflict=this.syntax.Conflict,SearchPath=this.header.SearchPath,
            Clock=this.usesClock?Now:null,ChecksLength=true,KeepsOrder=keepsOrder
        };
    }
    private PgSyntax Text(string prefix,PlPiece piece,string suffix="")=>new(prefix+piece.Text+suffix,this.header.Body,piece.Start-prefix.Length);
    private TranslationUnsupportedException Unsupported(int start,string message)=>new PgSyntax("",this.header.Body,start).Unsupported(0,"PGP011",message);

    // ---- 式 ----
    private static void Check(PgBinder binder){
        if(binder.Warnings.Count>0){throw new TranslationUnsupportedException(binder.Warnings[0].Code,binder.Warnings[0].Message,binder.Warnings[0].Line,binder.Warnings[0].Column);}
    }
    private string Code(BoundExpression value,PgType type)=>this.emitter.VariableResult(value.Type==type.Descriptor?value:new BoundConvert(value,type.Descriptor,-1));
    // record の名前が切れ端に出てくれば、列を読んだと見なす。
    private T Bound<T>(PgBinder binder,PlPiece piece,Func<T> bind){
        var result=bind();
        Check(binder);
        foreach(var variable in this.records){
            if(this.contents.GetValueOrDefault(variable) is not{Shape:{} shape} content||!piece.Text.Contains(variable.Name,StringComparison.OrdinalIgnoreCase)){continue;}
            shape.Reads++;
            if(!content.IsAssigned){shape.IsFlagUsed=true;}
        }
        return result;
    }
    /// <summary>式の値を、その型の変数に入る C# の式にする。</summary>
    private string Expression(PlPiece piece,PgType type){
        var text=this.Text("SELECT ",piece);
        var binder=this.Binder(text);
        return this.Code(this.Bound(binder,piece,()=>binder.Routine(text.Query(),null,type)),type);
    }
    private string Condition(PlPiece piece){
        var text=this.Text("SELECT ",piece);
        var binder=this.Binder(text);
        return this.emitter.ConditionResult(this.Bound(binder,piece,()=>binder.Test(text.Query())));
    }

    // ---- 書き出し ----
    private void Line(string text)=>this.code.Append(' ',this.indent*4).Append(text).Append('\n');
    private void Open(string text){
        this.Line(text+"{");
        this.indent++;
    }
    private void Close(string suffix=""){
        this.indent--;
        this.Line("}"+suffix);
    }

    // ---- record の中身 ----
    private static ImmutableDictionary<Variable,Content> Merge(ImmutableDictionary<Variable,Content> left,ImmutableDictionary<Variable,Content> right){
        foreach(var variable in left.Keys.Union(right.Keys)){
            var (a,b)=(left.GetValueOrDefault(variable),right.GetValueOrDefault(variable));
            left=left.SetItem(variable,a.IsMixed||b.IsMixed||a.Shape is not null&&b.Shape is not null&&!ReferenceEquals(a.Shape,b.Shape)?new(null,false,true)
                :new(a.Shape??b.Shape,a.IsAssigned&&b.IsAssigned,false));
        }
        return left;
    }
    private void Contain(Variable variable,Content content){
        this.contents=this.contents.SetItem(variable,content);
        foreach(var watcher in this.watchers){watcher.Add(this.contents);}
    }
    // 繰り返しの2回目には、本体の後ろで入れた行が残っている。前の方で読んだ形と違えば、断る。
    private void CheckLoop(int start,ImmutableDictionary<Variable,Content> before,Dictionary<Shape,int> reads){
        foreach(var (variable,content) in before){
            if(content.Shape is{} shape&&shape.Reads>reads.GetValueOrDefault(shape)&&this.contents.GetValueOrDefault(variable) is var after&&(after.IsMixed||!ReferenceEquals(after.Shape,shape))){
                throw this.Unsupported(start,$"繰り返しの中で、変数 {variable.Name} に違う形の行を入れています。");
            }
        }
    }
    private Dictionary<Shape,int> Reads()=>this.records.SelectMany(static variable=>variable.Shapes).ToDictionary(static shape=>shape,static shape=>shape.Reads);
}
/// <summary>関数か手続きの定義から読んだ、本体と指定。</summary>
/// <param name="Text">定義の全体。</param>
/// <param name="Body">文字で書いた本体。BEGIN ATOMIC か RETURN の形なら、定義の全体。</param>
internal sealed record PgRoutineHeader(PgSyntax Text,Pg.CreateFunctionStmt Function,string Language,string Body,bool HasBody,string[] SearchPath,bool IsStrict,bool IsOwner);
