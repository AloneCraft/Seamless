using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;

namespace Seamless.Database.MySql;

internal sealed record MySqlViewRow(string Name,string? Definition,string Connection);
internal sealed record MySqlRoutineRow(string Name,string Kind,string? Definition,string Mode,string Connection,string Database,string? Language);
internal sealed record MySqlParameterRow(string Routine,string Kind,int Position,string? Mode,string? Name,string Type,string Declared,long? Length,int? Precision,int? Scale,int? Digits,string? Collation){
    internal MySqlColumnType ColumnType=>new(this.Type,this.Declared,this.Length,this.Precision,this.Scale,this.Digits,this.Collation);
}

/// <summary>
/// ビュー、関数、手続き、CHECK 制約の定義を、同じ結果になる T-SQL へ直して、目録に入れる形にする。
/// 直せない物は、理由を知らせて外す。外した物を使う物も、外す。
/// </summary>
/// <param name="table">取り込む表。取り込まない表は null。</param>
/// <param name="columns">ビューの列。</param>
internal sealed class MySqlDefinitionReader(string database,string collation,int divisionDigits,Func<string,MySqlRelation?> table,Func<string,(string Name,MySqlColumnType Type)[]> columns,
    IEnumerable<MySqlViewRow> views,IEnumerable<MySqlRoutineRow> routines,ILookup<(string Routine,string Kind),MySqlParameterRow> parameters,IEnumerable<string> tables,
    Action<CompatibilityObjectKind,string,string,string> issue){
    /// <summary>書き出しのときに、MySQL へ足した補助の関数。元の定義には無いので、取り込まない。</summary>
    internal const string Support="seamless__";
    private readonly Dictionary<string,MySqlViewRow> views=views.ToDictionary(static view=>view.Name,StringComparer.OrdinalIgnoreCase);
    private readonly MySqlRoutineRow[] routines=[..routines.Where(static routine=>!routine.Name.StartsWith(Support,StringComparison.OrdinalIgnoreCase))];
    private readonly MySqlRoutineRow[] helpers=[..routines.Where(static routine=>routine.Name.StartsWith(Support,StringComparison.OrdinalIgnoreCase))];
    // 値が null の物は、取り込めない。作っている途中の物は、まだ無い。
    private readonly Dictionary<string,(MySqlRelation Relation,ViewCatalog Catalog)?> doneViews=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,(MySqlSignature Signature,RoutineCatalog? Catalog,HashSet<string> Calls)?> doneRoutines=new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> tables=new(tables,StringComparer.OrdinalIgnoreCase);

    private MySqlContext Context(HashSet<string>? calls=null)=>new(database,collation,divisionDigits,name=>table(name)??this.View(name)?.Relation,name=>{
        var signature=this.Routine(name)?.Signature;
        if(signature is not null){calls?.Add(signature.Name);}
        return signature;
    }){Support=this.IsSupport};
    private readonly Dictionary<string,bool> supports=new(StringComparer.Ordinal);
    // 補助の関数の、引数、戻り値、設定、本文が、書き出すときの物と同じか。
    private bool IsSupport(string name){
        if(this.supports.TryGetValue(name,out var same)){return same;}
        var row=this.helpers.FirstOrDefault(helper=>helper.Name.Equals(Support+name,StringComparison.OrdinalIgnoreCase)&&helper.Kind=="FUNCTION");
        const string middle=" DETERMINISTIC NO SQL SQL SECURITY INVOKER ";
        if(row is{Definition:{} body}&&MySqlSupport.Definition(name)?.Split(middle,2) is [var head,var expected]){
            var all=parameters[(row.Name,row.Kind)].OrderBy(static parameter=>parameter.Position).ToArray();
            var written=$"CREATE FUNCTION {Support}{name}({string.Join(",",all.Skip(1).Select(static parameter=>parameter.Name+" "+parameter.Declared))}) RETURNS {all.FirstOrDefault()?.Declared}";
            same=expected==body&&written==head.Replace(" CHARACTER SET utf8mb4","",StringComparison.Ordinal).Replace(" COLLATE utf8mb4_0900_bin","",StringComparison.Ordinal)
                &&row.Mode.Split(',').ToHashSet(StringComparer.Ordinal).SetEquals(MySqlSupport.Session.Split('\'')[1].Split(','));
        }
        return this.supports[name]=same;
    }
    private void Note(CompatibilityObjectKind kind,string name,MySqlReader reader){
        foreach(var (code,text) in reader.Notes){issue(kind,name,code,text);}
    }
    internal ViewCatalog[] Views()=>[..this.views.Keys.Order(StringComparer.Ordinal).Select(name=>this.View(name)?.Catalog).OfType<ViewCatalog>()];
    /// <summary>関数と手続き。呼び出す先を取り込めなければ、呼び出す側も外す。</summary>
    internal RoutineCatalog[] Routines(){
        foreach(var routine in this.routines){this.Routine(routine.Name);}
        for(var removed=true;removed;){
            removed=false;
            foreach(var (name,value) in this.doneRoutines.ToArray()){
                if(value is{} done&&done.Calls.FirstOrDefault(call=>this.doneRoutines.GetValueOrDefault(call) is null) is{} missing){
                    issue(Kind(done.Signature),done.Signature.Name,"ROUTINE",$"取り込みません。呼び出す {missing} を取り込まないためです。");
                    this.doneRoutines[name]=null;
                    removed=true;
                }
            }
        }
        return [..this.doneRoutines.Values.Select(static value=>value?.Catalog).OfType<RoutineCatalog>().OrderBy(static routine=>routine.Name,StringComparer.Ordinal)];
    }
    private static CompatibilityObjectKind Kind(MySqlSignature signature)=>signature.IsFunction?CompatibilityObjectKind.ScalarFunction:CompatibilityObjectKind.StoredProcedure;

    // ---- ビュー ----
    private (MySqlRelation Relation,ViewCatalog Catalog)? View(string name){
        if(this.doneViews.TryGetValue(name,out var done)){return done;}
        if(!this.views.TryGetValue(name,out var row)){return null;}
        this.doneViews.Add(row.Name,null);
        try{
            if(string.IsNullOrEmpty(row.Definition)){throw new NotSupportedException("定義を読む権限(SHOW VIEW)がありません。");}
            var types=columns(row.Name).Select(static column=>(column.Name,Type:Fitted(column.Type))).ToArray();
            var unstable=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var reader=new MySqlReader(this.Context(),row.Connection);
            var definition=reader.View(row.Definition,types,unstable);
            var catalog=new ViewCatalog(row.Name,[..types.Select(static (column,index)=>new ColumnCatalog(index,column.Name,Type(column.Type),false))],null,$"CREATE VIEW [dbo].{MySqlReader.Quote(row.Name)} AS {definition}");
            this.Note(CompatibilityObjectKind.View,row.Name,reader);
            return this.doneViews[row.Name]=(new(row.Name,types,[],unstable){IsView=true},catalog);
        }catch(NotSupportedException error){
            issue(CompatibilityObjectKind.View,row.Name,"VIEW","このビューは取り込みません。"+error.Message);
            return null;
        }
    }
    private static DatabaseType Type(MySqlColumnType type)=>MySqlTypes.Map(type,true,out var reason,out _)??throw new NotSupportedException($"型 {type.Declared}: {reason}");
    // 計算で作った列の型は、表の列に書ける長さや桁を超えることがある。
    private static MySqlColumnType Fitted(MySqlColumnType type)=>type switch{
        {Name:"varchar" or "char",Length:0}=>type with{Length=1},
        {Name:"varchar",Length:>4000}=>type with{Name="longtext"},
        {Name:"varbinary" or "binary",Length:0}=>new("varchar","varchar(1)",1,Collation:"utf8mb4_0900_ai_ci"),
        {Name:"varbinary",Length:>8000}=>type with{Name="longblob"},
        {Name:"decimal",Precision:>28}=>type with{Precision=28},
        _=>type
    };

    // ---- 関数と手続き ----
    private (MySqlSignature Signature,RoutineCatalog? Catalog,HashSet<string> Calls)? Routine(string name){
        if(this.doneRoutines.TryGetValue(name,out var done)){return done;}
        if(this.routines.Where(routine=>routine.Name.Equals(name,StringComparison.OrdinalIgnoreCase)).ToArray() is not{Length:>0} found){return null;}
        var row=found[0];
        this.doneRoutines.Add(row.Name,null);
        var isFunction=row.Kind=="FUNCTION";
        var kind=isFunction?CompatibilityObjectKind.ScalarFunction:CompatibilityObjectKind.StoredProcedure;
        try{
            if(found.Length>1||this.tables.Contains(row.Name)||this.views.ContainsKey(row.Name)){throw new NotSupportedException("同じ名前の表、ビュー、関数、手続きがほかにあります。取り込んだ後は、名前が重なります。");}
            if(row.Definition is null){throw new NotSupportedException("定義を読む権限(SHOW_ROUTINE)がありません。");}
            if(row.Language is not(null or "SQL")){throw new NotSupportedException($"{row.Language} で書かれています。");}
            var all=parameters[(row.Name,row.Kind)].OrderBy(static parameter=>parameter.Position).ToArray();
            var signature=new MySqlSignature(row.Name,isFunction,[..all.Where(static parameter=>parameter.Position>0).Select(static parameter=>new MySqlParameter(parameter.Name,parameter.Mode!,parameter.ColumnType))],
                all.Where(static parameter=>parameter.Position==0).Select(static parameter=>(MySqlColumnType?)parameter.ColumnType).FirstOrDefault());
            if(!isFunction&&signature.Parameters is [..var given,{Name:"@@return",Mode:"OUT",Type.Name:"int"}]){signature=signature with{Parameters=given,ReturnsStatus=true};}
            var calls=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // 手続きは、自分を呼べる。
            if(!isFunction){this.doneRoutines[row.Name]=(signature,null,calls);}
            var reader=new MySqlReader(this.Context(calls),row.Connection);
            var definition=reader.Routine(new(signature,row.Definition,MySqlMode.Of(row.Mode),row.Database));
            var catalog=SqlServerRoutineCatalogReader.PrepareRoutine(new("dbo",row.Name,isFunction?RoutineKind.ScalarFunction:RoutineKind.StoredProcedure,signature.Returns is{} returns?Type(returns):null,
                [..signature.Parameters.Select(static (parameter,index)=>new ParameterCatalog(index+1,MySqlReader.Variable(parameter.Name!),Type(parameter.Type),parameter.Mode!="IN"))],[],definition,false,0,0){SourceObjectType=isFunction?"FN":"P"},
                analyzeRoutines:true,retainUnsupportedRoutines:true,MySqlTypes.Collation(collation)??"Ordinal");
            this.Note(kind,row.Name,reader);
            return this.doneRoutines[row.Name]=(signature with{Reads=reader.Reads},catalog,calls);
        }catch(NotSupportedException error){
            issue(kind,row.Name,"ROUTINE",$"この{(isFunction?"関数":"手続き")}は取り込みません。"+error.Message);
            return this.doneRoutines[row.Name]=null;
        }
    }

    // ---- CHECK 制約 ----
    /// <summary>条件を直す。直せなければ null を返し、reason に理由を入れる。直せても違いが残るときは、reason に違いを入れる。</summary>
    internal CheckConstraintCatalog? Check(string tableName,string name,string definition,bool enforced,out string? reason){
        reason=null;
        try{
            var sql=new MySqlReader(this.Context(),collation).Check(MySqlSyntax.Expression(Written(definition),default),columns(tableName));
            if(SqlServerConstraintExpression.Parse(sql,check:true) is{} expression){
                var spaced=columns(tableName).Where(static column=>column.Type.Name=="char").Select(static column=>column.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if(Columns(expression).Any(spaced.Contains)){reason="char の列に、後ろに空白を付けた値を入れると、エラーになることがあります。元の DB では、後ろの空白を消してから調べます。";}
                return new(name,sql,!enforced){Expression=expression};
            }
            reason="取り込んだ後の制約に書けない計算が含まれています。";
        }catch(NotSupportedException error){reason=error.Message;}
        return null;
    }
    private static IEnumerable<string> Columns(SqlServerConstraintExpression item){
        if(item.Column is{} column){yield return column;}
        foreach(var part in new[]{item.Left,item.Right,item.Alternative}.Concat(item.Arguments??[]).OfType<SqlServerConstraintExpression>().SelectMany(Columns)){yield return part;}
    }
    /// <summary>知らせに書く条件。文字を戻せなければ、目録のまま書く。</summary>
    internal static string Shown(string definition){
        try{return Decoded(definition);}catch(NotSupportedException){return definition;}
    }
    /// <summary>目録の条件と計算列の式を、そのまま SQL に書ける形へ戻す。</summary>
    internal static string Written(string definition){
        definition=Decoded(definition);
        // 引用符と \ の前に、\ を付けた形になっている。
        var text=new global::System.Text.StringBuilder();
        for(var index=0;index<definition.Length;index++){
            if(definition[index]=='\\'&&index+1<definition.Length){index++;}
            text.Append(definition[index]);
        }
        return text.ToString();
    }
    /// <summary>目録の条件は、UTF-8 の1バイトを1文字として書いてある。元の文字に戻す。</summary>
    internal static string Decoded(string definition){
        if(definition.All(char.IsAscii)){return definition;}
        try{
            if(definition.All(static character=>character<='\u00FF')){return new global::System.Text.UTF8Encoding(false,true).GetString(global::System.Text.Encoding.Latin1.GetBytes(definition));}
        }catch(global::System.Text.DecoderFallbackException){}
        throw new NotSupportedException("条件の文字を、目録から正しく読めません。");
    }
}
