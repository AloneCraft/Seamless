using System.Globalization;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.SqlTranslation;

namespace Seamless.Database.Oracle;

internal sealed partial class OracleWriter{
    /// <summary>文字の主キーに足す索引の名前の、後ろに付ける文字。</summary>
    internal const string TextIndex="_TEXT";
    /// <summary>
    /// 長さを制限する制約が要る列か。比べる値が途中で切られる長い行を入れると、違う文字が黙って同じになる。入れるときに止める。
    /// </summary>
    internal static bool LimitsKey(SqlTypeDescriptor type,string collation)=>SqlTypeRules.IsString(type)&&type.Name!="xml"&&!IsLarge(type)&&type.Length is not(>0 and<=OracleCollation.SafeLength)
        &&OracleCollation.Name(type.Collation??collation)!=OracleCollation.Binary;
    /// <summary>
    /// 表を作る文。外部キーは、相手の表が先に要るので <see cref="ForeignKeys"/> に分ける。
    /// NULL を許さない文字の列でも、空の文字列が NULL になるので、キーの列のほかは NOT NULL を付けない。
    /// </summary>
    internal IReadOnlyList<string> Table(string schema,TableCatalog table){
        if(table.TemporalPeriod is not null||table.MemoryOptimized is not null){throw new NotSupportedException("SQL Server にしか無い機能を使う表は、Oracle の形で書けません。 "+table.Name);}
        this.Begin(schema,[]);
        this.constraint=true;
        var row=Row(schema,table);
        var name=this.Relation(schema,table.Name);
        var computed=this.Formulas(schema,table,row);
        // 制約の式も、表の行を読む式として型を決める。
        var constraints=table.CheckConstraints.Select(check=>(check.Name,Condition:this.Native(schema,table,check.Expression??throw new NotSupportedException("CHECK の式を読めません。 "+check.Name)))).ToArray();
        var query=new NativeQuery(row,[..constraints.Select(static check=>new NativeFilter(check.Condition))]);
        var described=this.types.Query(query);
        var empties=this.states.Query(query);
        var texts=new HashSet<string>(StringComparer.Ordinal);
        var (parts,limits)=(new List<string>(),new List<string>());
        // 式の索引には、計算列の名前を書けない。計算列の式をそのまま書く。
        var expressions=new Dictionary<string,string>(StringComparer.Ordinal);
        string Indexed(string column)=>expressions.GetValueOrDefault(column)??this.Quote(column);
        foreach(var column in table.Columns){
            var type=described.GetValueOrDefault(column.Name)??throw new NotSupportedException("列の型が決まりません。 "+table.Name+"."+column.Name);
            if(type.Name=="decimal"&&type.Precision is null){throw new NotSupportedException("桁の決まっていない小数は、Oracle の表に作れません。 "+table.Name+"."+column.Name);}
            if(SqlTypeRules.IsString(type)&&type.Name!="xml"){
                texts.Add(column.Name);
                // 比べ方は式に書く。同じ比べ方が無い列は、作る前に断る。
                var collation=OracleCollation.Name(this.Collation(type));
                if(LimitsKey(type,source.DefaultCollation)){
                    limits.Add("CHECK ("+OracleCollation.Fits(this.Trims(type)?"RTRIM("+this.Quote(column.Name)+")":this.Quote(column.Name),collation)+")");
                }
            }
            var text=this.Quote(column.Name)+" "+Type(type);
            if(column.IsIdentity){text+=Identity(column,type);}
            else if(computed.TryGetValue(column.Name,out var formula)){text+=" GENERATED ALWAYS AS ("+(expressions[column.Name]=this.Computed(schema,table,column,formula,type))+") VIRTUAL";}
            // 書けない既定値は外す。下見に出すのは、表を書かせる側。
            else if(column.DefaultDefinition is not null&&this.DefaultProblem(schema,table,column) is null){text+=" DEFAULT "+this.Default(schema,table,column,type);}
            parts.Add(text+(column.Type.IsNullable||empties[column.Name].Empty?"":" NOT NULL"));
        }
        if(table.PrimaryKey is{} primary){parts.Add("CONSTRAINT "+this.Quote(primary.Name)+" PRIMARY KEY ("+string.Join(",",primary.Columns.Select(key=>this.Quote(key.Name)))+")");}
        foreach(var (check,condition) in constraints){
            // CHECK は「偽」のときだけ断る。空の文字列を NULL のままにすると、偽が不明になって通ってしまう。
            this.exact=true;
            var before=this.unsettled.Count;
            string text;
            try{text=this.Expression(condition);}finally{this.exact=false;}
            if(text.Contains("NLS_UPPER",StringComparison.Ordinal)&&text.AsSpan().ContainsAny('ı','İ')){throw new NotSupportedException("大文字に直してから比べる制約に、点の無い i があります。 "+check);}
            // 今の行を確かめていない制約は、行を入れた後に働かせる。
            var state=table.CheckConstraints.First(item=>item.Name==check);
            parts.Add("CONSTRAINT "+this.Quote(check)+" CHECK "+(text.StartsWith('(')?text:"("+text+")")+(state.IsDisabled||state.IsNotTrusted?" DISABLE":""));
            if(state.IsDisabled||state.IsNotTrusted){this.unsettled.RemoveRange(before,this.unsettled.Count-before);}
            Allowed(text,"CHECK "+check);
        }
        limits.AddRange(this.unsettled.Distinct().Select(static condition=>"CHECK ("+condition+")"));
        List<string> result=["CREATE TABLE "+name+"("+string.Join(",",parts.Concat(limits))+")"];
        // 取り込み直すときに、NULL を空の文字列へ戻せるようにする。
        result.AddRange(table.Columns.Where(column=>!column.Type.IsNullable&&empties[column.Name].Empty&&!computed.ContainsKey(column.Name))
            .Select(column=>"COMMENT ON COLUMN "+name+"."+this.Quote(column.Name)+" IS '"+OracleCatalogReader.EmptyMark+"'"));
        // Oracle の主キーは、大文字と小文字や後ろの空白を区別する。同じとみなす文字の重なりは、別の索引で防ぐ。
        if(table.PrimaryKey is{} key&&key.Columns.Any(column=>texts.Contains(column.Name))){result.Add(Unique(key.Name+TextIndex,key.Columns));}
        result.AddRange(table.UniqueKeys.Select(unique=>Unique(unique.Name,unique.Columns)));
        // 重複を許す索引は、速さだけに関わる。索引にできない長い文字の列と、行の持ち方の違う索引は作らない。
        result.AddRange(table.SecondaryIndexes.Where(index=>!empties[index.Column].Large).Select(index=>Index(index.Name,[new(index.Column,false)])));
        foreach(var index in table.AdditionalIndexes??[]){
            // 読めなかった索引には、条件の付いた一意の索引が含まれる。黙って落とすと、重複を防げなくなる。
            if(index.Definition is not{} definition){throw new NotSupportedException("この索引は、Oracle の形で書けません。 "+index.Name+" "+index.UnsupportedReason);}
            if(definition.Options.IgnoreDuplicateKeys){throw new NotSupportedException("重複した行を黙って捨てる索引は、Oracle にはありません。 "+index.Name);}
            if(definition.IsUnique){result.Add(Unique(index.Name,definition.Keys));}
            else if(definition.Kind is SqlAdditionalIndexKind.Clustered or SqlAdditionalIndexKind.Nonclustered&&!definition.Keys.Any(column=>empties[column.Name].Large)){result.Add(Index(index.Name,definition.Keys));}
        }
        return result;

        string Unique(string index,IReadOnlyList<KeyColumnCatalog> columns){
            // 空白だけの文字も、1つの値として重なりを防ぐ。後ろの空白を落として NULL にすると、索引に入らない。
            var keys=columns.Select(column=>this.RowKey(described[column.Name]!,new(table.Columns.First(item=>item.Name==column.Name).Type.IsNullable,false,empties[column.Name].Large),Indexed(column.Name),null,"重複を防ぐ")).ToList();
            // SQL Server の一意は、NULL も1つしか許さない。Oracle は、全部が NULL の行を索引に入れない。
            if(columns.All(column=>table.Columns.First(item=>item.Name==column.Name).Type.IsNullable)){keys.Add("CASE WHEN "+string.Join(" AND ",columns.Select(column=>Indexed(column.Name)+" IS NULL"))+" THEN 1 END");}
            return "CREATE UNIQUE INDEX "+this.Relation(schema,index)+" ON "+name+"("+string.Join(",",keys)+")";
        }
        string Index(string index,IReadOnlyList<KeyColumnCatalog> columns)=>
            "CREATE INDEX "+this.Relation(schema,index)+" ON "+name+"("+string.Join(",",columns.Select(column=>Key(column)+(column.IsDescending?" DESC":"")))+")";
        // 問い合わせの条件に書く形と同じ式にする。違う式では、索引が使われない。
        string Key(KeyColumnCatalog column){
            var type=described[column.Name]!;
            if(!texts.Contains(column.Name)){return column.IsDescending?Indexed(column.Name):this.Quote(column.Name);}
            return (this.Trims(type)?"RTRIM("+Indexed(column.Name)+")":Indexed(column.Name))+" COLLATE "+OracleCollation.Name(this.Collation(type));
        }
    }
    // 番号の始まりが範囲の外にならないように、範囲をいつも書く。行を入れるまでは、元の番号を書き込めるようにする。
    private static string Identity(ColumnCatalog column,SqlTypeDescriptor type){
        var (minimum,maximum)=IdentityRange(type);
        if(decimal.Truncate(column.IdentitySeed)!=column.IdentitySeed||decimal.Truncate(column.IdentityIncrement)!=column.IdentityIncrement||column.IdentityIncrement==0||column.IdentitySeed<minimum||column.IdentitySeed>maximum){
            throw new NotSupportedException("番号の始まりか増え方が、列の型に合いません。 "+column.Name);
        }
        return FormattableString.Invariant($" GENERATED BY DEFAULT AS IDENTITY (START WITH {column.IdentitySeed:0} INCREMENT BY {column.IdentityIncrement:0} MINVALUE {minimum:0} MAXVALUE {maximum:0})");
    }
    /// <summary>番号の列に入る、いちばん小さい番号と、いちばん大きい番号。</summary>
    internal static (decimal Minimum,decimal Maximum) IdentityRange(SqlTypeDescriptor type)=>type.Name switch{
        "tinyint"=>(byte.MinValue,byte.MaxValue),
        "smallint"=>(short.MinValue,short.MaxValue),
        "int"=>(int.MinValue,int.MaxValue),
        "bigint"=>(long.MinValue,long.MaxValue),
        "decimal" when type.Scale is null or 0&&type.Precision<=27=>(1-(decimal)global::System.Numerics.BigInteger.Pow(10,type.Precision.Value),(decimal)global::System.Numerics.BigInteger.Pow(10,type.Precision.Value)-1),
        _=>throw new NotSupportedException("この型の列には、Oracle の番号を付けられません。 "+type)
    };
    /// <summary>行を入れた後に、今の行を確かめないまま、制約を働かせる文。</summary>
    internal IReadOnlyList<string> UntrustedChecks(string schema,TableCatalog table)=>[..table.CheckConstraints.Where(static check=>!check.IsDisabled&&check.IsNotTrusted)
        .Select(check=>"ALTER TABLE "+this.Relation(schema,table.Name)+" MODIFY CONSTRAINT "+this.Quote(check.Name)+" ENABLE NOVALIDATE")];
    /// <summary>外部キーを付ける文。表をすべて作った後に使う。</summary>
    internal IReadOnlyList<string> ForeignKeys(string schema,TableCatalog table)=>[..table.ForeignKeys.Select(key=>{
        foreach(var column in key.Columns){
            if(table.Columns.First(item=>item.Name==column.Column).Type.RuntimeType==typeof(string)){throw new NotSupportedException("文字の列の外部キーは、大文字と小文字の扱いが違うため、Oracle の形で書けません。 "+key.Name);}
        }
        if(key.UpdateAction is not ("NO_ACTION" or "NO ACTION" or "")){throw new NotSupportedException("親のキーを書き換えたときの動きは、Oracle にはありません。 "+key.Name);}
        var action=key.DeleteAction switch{"CASCADE"=>" ON DELETE CASCADE","SET_NULL" or "SET NULL"=>" ON DELETE SET NULL","NO_ACTION" or "NO ACTION" or ""=>"",
            _=>throw new NotSupportedException("親の行を消したときのこの動きは、Oracle にはありません。 "+key.Name)};
        return "ALTER TABLE "+this.Relation(schema,table.Name)+" ADD CONSTRAINT "+this.Quote(key.Name)+" FOREIGN KEY ("+string.Join(",",key.Columns.Select(column=>this.Quote(column.Column)))+") REFERENCES "
            +this.Relation(key.ReferencedSchema,key.ReferencedTable)+"("+string.Join(",",key.Columns.Select(column=>this.Quote(column.ReferencedColumn)))+")"+action
            +(key.IsDisabled?" DISABLE":key.IsNotTrusted?" ENABLE NOVALIDATE":"");
    })];
    /// <summary>列の既定値を Oracle の形で書けない理由。書けるか、既定値が無ければ null。</summary>
    internal string? DefaultProblem(string schema,TableCatalog table,ColumnCatalog column){
        if(column.DefaultDefinition is null){return null;}
        // 手続きを書いている途中にも調べるので、型や引数を混ぜない。
        var writer=new OracleWriter(source,filled,owners);
        writer.Begin(schema,[]);
        writer.constraint=true;
        try{
            _=writer.Default(schema,table,column,this.ColumnType(schema,table.Name,column.Name));
            return null;
        }catch(NotSupportedException error){return error.Message;}
    }
    private string Default(string schema,TableCatalog table,ColumnCatalog column,SqlTypeDescriptor type){
        var expression=column.DefaultExpression??throw new NotSupportedException("既定値の式を読めません。 "+table.Name+"."+column.Name);
        switch(expression.Operation){
            // 既定値の中では補助の関数を呼べないので、300分の1秒に丸める計算をそのまま書く。SYSTIMESTAMP は、1つの文の中では同じ時刻。
            case SqlConstraintOperation.GetDate when type.Name is "datetime" or "datetime2":return Clock("SYSTIMESTAMP",type);
            case SqlConstraintOperation.GetUtcDate when type.Name is "datetime" or "datetime2":return Clock("SYS_EXTRACT_UTC(SYSTIMESTAMP)",type);
            case SqlConstraintOperation.NewId when type.Name=="uniqueidentifier":return "SYS_GUID()";
        }
        var value=this.Native(schema,table,expression);
        if(Constant(value) is{} number&&SqlTypeRules.IsNumeric(type)&&type.Name is not("real" or "float")){return this.Literal(Rounded(number,type));}
        _=this.types.Of(value);
        var text=this.ConvertTo(value,null,type);
        Allowed(text,table.Name+"."+column.Name+" の既定値");
        return text;
    }
    internal static NativeTable Row(string schema,TableCatalog table)=>new(schema,table.Name,table.Name,
        [..table.Columns.Select(static column=>new NativeColumn(column.Name,column.Type.RuntimeType?.FullName??"",column.Type.IsNullable))],[..(table.PrimaryKey?.Columns??[]).Select(static key=>key.Name)]);
    // 計算列の式は、表の行から選ぶ列として型を決める。
    private Dictionary<string,NativeExpression> Formulas(string schema,TableCatalog table,NativeTable row){
        var formulas=table.Columns.Where(static column=>column.ComputedDefinition is not null).ToDictionary(static column=>column.Name,
            column=>this.Native(schema,table,column.ComputedExpression??throw new NotSupportedException("計算列の式を読めません。 "+table.Name+"."+column.Name)),StringComparer.Ordinal);
        if(formulas.Count>0){
            var query=new NativeQuery(row,[new NativeSelect([..formulas.Select(static item=>new NativeProjection(item.Key,item.Value))])]);
            _=this.types.Query(query);
            _=this.states.Query(query);
        }
        return formulas;
    }
    /// <summary>
    /// 計算列の型を、SQL Server と同じく計算式から決めた表。公開した C# の string は、長さを持たないことがある。
    /// 書けない式の表は、そのまま返す。理由は、表を書くときに出る。
    /// </summary>
    internal TableCatalog WithComputedTypes(string schema,TableCatalog table){
        if(table.Columns.All(static column=>column.ComputedDefinition is null)){return table;}
        this.Begin(schema,[]);
        this.constraint=true;
        try{
            var formulas=this.Formulas(schema,table,Row(schema,table));
            return table with{Columns=[..table.Columns.Select(column=>{
                if(!formulas.TryGetValue(column.Name,out var formula)||source.Column(schema,table.Name,column.Name) is not{} known){return column;}
                var type=this.types.Get(formula);
                return SqlTypeRules.IsString(known)&&SqlTypeRules.IsString(type)
                    ?column with{Type=column.Type with{SqlTypeName=type.Name,Precision=type.Precision,Scale=type.Scale,MaximumLength=type.Length is>0?type.Length:null,Collation=type.Collation??column.Type.Collation}}:column;
            })]};
        }catch(NotSupportedException){return table;}
    }
    private string Computed(string schema,TableCatalog table,ColumnCatalog column,NativeExpression formula,SqlTypeDescriptor type){
        var owner=table.Name+"."+column.Name+" の計算式";
        // 計算列の値は、行を書き出す前に調べない。空の文字列になりうる式は、ここで見分ける。
        if(SqlTypeRules.IsString(type)&&this.states.Get(formula).Empty){
            if(column.Type.IsNullable){throw Ambiguous(owner);}
            if(source.IsUnique(schema,table.Name,column.Name)){throw new NotSupportedException("一意の決まりのある計算列が、空の文字列になりえます。Oracle では NULL になるため、書けません。 "+owner);}
        }
        // 計算した文字の長さは、Oracle が大きめに見積もる。列の型に直してから入れる。
        var text=this.Typed(this.ConvertTo(formula,null,type),type);
        Allowed(text,owner);
        if(text.Contains("SYSTIMESTAMP",StringComparison.Ordinal)||text.Contains("SYS_GUID",StringComparison.Ordinal)){throw new NotSupportedException("読むたびに値の変わる式は、Oracle の計算列にできません。 "+owner);}
        return text;
    }
    private static string Clock(string now,SqlTypeDescriptor type){
        var digits=type.Name=="datetime"?3:type.Scale??7;
        return FormattableString.Invariant($"CAST(TRUNC({now},'MI') AS TIMESTAMP({digits}))+NUMTODSINTERVAL(ROUND(ROUND(EXTRACT(SECOND FROM {now})*300)/300,{digits}),'SECOND')");
    }
    private static decimal? Constant(NativeExpression value)=>value switch{
        NativeConstantExpression{Value:int number}=>number,
        NativeConstantExpression{Value:decimal number}=>number,
        NativeUnaryExpression{Operator:"-"} negative=>-Constant(negative.Operand),
        _=>null
    };
    // 定数は、書くときに桁を合わせ、入ることを確かめる。
    private static decimal Rounded(decimal number,SqlTypeDescriptor type){
        if(type.Name is "tinyint" or "smallint" or "int" or "bigint"){
            var (minimum,maximum)=IdentityRange(type);
            var whole=decimal.Truncate(number);
            return whole>=minimum&&whole<=maximum?whole:throw new NotSupportedException("既定値が、列の型に入りません。");
        }
        var (precision,scale)=type.Name switch{"money"=>(19,4),"smallmoney"=>(10,4),_=>(type.Precision??18,(int)(type.Scale??0))};
        var result=decimal.Round(number,Math.Min(scale,28),MidpointRounding.AwayFromZero);
        return precision-scale>28||Math.Abs(result)<(decimal)Math.Pow(10,precision-scale)?result:throw new NotSupportedException("既定値が、列の桁に入りません。");
    }
    // CHECK と既定値の中では、パッケージの関数を呼べない。
    private static void Allowed(string text,string owner){
        if(text.Contains("."+OracleSupport.Package+".",StringComparison.Ordinal)){throw new NotSupportedException("補助の関数が要る式は、Oracle では制約と既定値と計算列に書けません。 "+owner);}
    }
    /// <summary>目録の制約の式を、書き手の式にする。</summary>
    private NativeExpression Native(string schema,TableCatalog table,SqlServerConstraintExpression expression){
        return expression switch{
            {Operation:SqlConstraintOperation.Column,Column:{} name}=>new NativeColumnExpression(name),
            {Operation:SqlConstraintOperation.Int32,Integer:{} number}=>new NativeConstantExpression(number),
            {Operation:SqlConstraintOperation.Number,Literal:{} number} when decimal.TryParse(number,NumberStyles.Number,CultureInfo.InvariantCulture,out var value)=>new NativeConstantExpression(value),
            {Operation:SqlConstraintOperation.String,Literal:{} text}=>expression.Unicode?new NativeConstantExpression(text):new NativeSqlConversion(FormattableString.Invariant($"varchar({Math.Max(text.Length,1)})"),new NativeConstantExpression(text)),
            {Operation:SqlConstraintOperation.Null}=>new NativeConstantExpression(null),
            {Operation:SqlConstraintOperation.And}=>Both("&&"),{Operation:SqlConstraintOperation.Or}=>Both("||"),
            {Operation:SqlConstraintOperation.Equal}=>Both("=="),{Operation:SqlConstraintOperation.NotEqual}=>Both("!="),
            {Operation:SqlConstraintOperation.Less}=>Both("<"),{Operation:SqlConstraintOperation.LessOrEqual}=>Both("<="),
            {Operation:SqlConstraintOperation.Greater}=>Both(">"),{Operation:SqlConstraintOperation.GreaterOrEqual}=>Both(">="),
            {Operation:SqlConstraintOperation.IsNull}=>new NativeSqlOperator("IsNull",[Of(expression.Left)]),
            {Operation:SqlConstraintOperation.IsNotNull}=>new NativeUnaryExpression("!",new NativeSqlOperator("IsNull",[Of(expression.Left)])),
            {Operation:SqlConstraintOperation.Negate,Left:{Operation:SqlConstraintOperation.Int32,Integer:{} number}}=>new NativeConstantExpression(-number),
            {Operation:SqlConstraintOperation.Negate}=>new NativeUnaryExpression("-",Of(expression.Left)),
            {Operation:SqlConstraintOperation.Upper}=>Call("UPPER",Of(expression.Left)),
            {Operation:SqlConstraintOperation.Add}=>new NativeSqlOperator(IsText(expression.Left)&&IsText(expression.Right)?"Concat":"Add",[Of(expression.Left),Of(expression.Right)]),
            {Operation:SqlConstraintOperation.Subtract}=>new NativeSqlOperator("Subtract",[Of(expression.Left),Of(expression.Right)]),
            {Operation:SqlConstraintOperation.Multiply}=>new NativeSqlOperator("Multiply",[Of(expression.Left),Of(expression.Right)]),
            {Operation:SqlConstraintOperation.Replicate}=>new NativeSqlOperator("Replicate",[Of(expression.Left),Of(expression.Right)]),
            {Operation:SqlConstraintOperation.ReplaceNull}=>new NativeSqlOperator("IsNullValue",[Of(expression.Left),Of(expression.Right)]),
            {Operation:SqlConstraintOperation.Concat,Arguments:{} parts}=>Call("CONCAT",[..parts.Select(Of)]),
            {Operation:SqlConstraintOperation.Conditional}=>new NativeSqlOperator("Case",[Of(expression.Left),Of(expression.Right),Of(expression.Alternative)]),
            {Operation:SqlConstraintOperation.ConvertBit}=>new NativeSqlConversion("bit",Of(expression.Left)),
            {Operation:SqlConstraintOperation.ConvertNVarChar,Integer:{} length}=>new NativeSqlConversion(FormattableString.Invariant($"nvarchar({length})"),Of(expression.Left)),
            {Operation:SqlConstraintOperation.DateAddDay or SqlConstraintOperation.DateAddYear}=>Call("DATEADD",
                new NativeSqlOperator("Keyword",[new NativeConstantExpression(expression.Operation==SqlConstraintOperation.DateAddDay?"day":"year")]),Of(expression.Left),Of(expression.Right)),
            {Operation:SqlConstraintOperation.Like}=>Match(),
            // 逆の条件では、[ ] の書き方の外れる向きが、断るべき行を入れる側になる。
            {Operation:SqlConstraintOperation.NotLike}=>expression.Right?.Literal is{} form&&HasSet(form,IsBinary(expression.Left))?throw new NotSupportedException("NOT LIKE の [ ] の指定は、Oracle の形で書けません。 "+table.Name):new NativeUnaryExpression("!",Match()),
            {Operation:SqlConstraintOperation.GetDate}=>Call("GETDATE"),{Operation:SqlConstraintOperation.GetUtcDate}=>Call("GETUTCDATE"),
            {Operation:SqlConstraintOperation.SysDateTime}=>Call("SYSDATETIME"),{Operation:SqlConstraintOperation.SysUtcDateTime}=>Call("SYSUTCDATETIME"),
            _=>throw new NotSupportedException("制約か既定値か計算列のこの式は、まだ Oracle の形で書けません。 "+expression.Operation)
        };
        NativeExpression Of(SqlServerConstraintExpression? part)=>this.Native(schema,table,part??throw new NotSupportedException("制約か計算列の式を読めません。 "+table.Name));
        NativeBinaryExpression Both(string operation)=>new(operation,Of(expression.Left),Of(expression.Right)){UsesSqlNullSemantics=true};
        static NativeSqlOperator Call(string name,params NativeExpression[] arguments)=>new("Function",[new NativeConstantExpression(name),..arguments]);
        // 両方が varchar のときだけ、値の後ろに余った空白を無視する。
        NativeSqlOperator Match()=>new(IsUnicode(expression.Left)||IsUnicode(expression.Right)?"Like":"AnsiLike",[Of(expression.Left),expression.Right is{Operation:SqlConstraintOperation.String,Literal:{} form} right&&(right.Unicode||form.All(char.IsAscii))?new NativeConstantExpression(form):Of(expression.Right),new NativeConstantExpression(null),new NativeConstantExpression(null)]);
        bool IsUnicode(SqlServerConstraintExpression? part)=>part switch{
            {Operation:SqlConstraintOperation.String}=>part.Unicode,
            {Operation:SqlConstraintOperation.Column,Column:{} name}=>source.Column(schema,table.Name,name) is{} type&&SqlTypeRules.IsUnicode(type),
            {Operation:SqlConstraintOperation.Upper or SqlConstraintOperation.Replicate}=>IsUnicode(part.Left),
            _=>throw new NotSupportedException("LIKE で比べる式が varchar か nvarchar かが分からないため、書けません。 "+table.Name)
        };
        // 文字の番号で比べる列か。
        bool IsBinary(SqlServerConstraintExpression? part)=>part?.Operation switch{
            SqlConstraintOperation.Column=>source.Column(schema,table.Name,part.Column!) is{Collation:{} collation}&&SqlCollation.Get(collation).IsBinary,
            SqlConstraintOperation.Upper=>IsBinary(part.Left),
            _=>false
        };
        // 「+」は、両側が文字のときだけ、つなぐ。
        bool IsText(SqlServerConstraintExpression? part)=>part?.Operation switch{
            SqlConstraintOperation.Column=>source.Column(schema,table.Name,part.Column!) is{} type&&SqlTypeRules.IsString(type),
            SqlConstraintOperation.String or SqlConstraintOperation.Concat or SqlConstraintOperation.Upper or SqlConstraintOperation.Replicate or SqlConstraintOperation.ConvertNVarChar=>true,
            SqlConstraintOperation.ReplaceNull=>IsText(part.Left),
            SqlConstraintOperation.Conditional=>IsText(part.Right),
            SqlConstraintOperation.Add=>IsText(part.Left)&&IsText(part.Right),
            _=>false
        };
    }
}
