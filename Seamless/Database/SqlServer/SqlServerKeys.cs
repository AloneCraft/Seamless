using System.Text;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.Transfer;

namespace Seamless.Database.SqlServer;

/// <summary>
/// ほかの製品から取り込んだ表のキーと索引を、SQL Server で作れる形にそろえる。
/// SQL Server の文字の比べ方は、どれも後ろの空白の違いを無視する。長さの決まっていない列は、キーにできない。
/// </summary>
internal static class SqlServerKeys{
    private const string NotTrimmed="後ろの空白だけが違う値を、SQL Server は同じとみなします。";
    private const string NoLength="長さの決まっていない列は、SQL Server ではキーにできません。元の列に長さの上限を付けると、作れます。";
    /// <summary>主キーは900バイト、ほかのキーは1700バイトまで。</summary>
    private sealed record UniqueKey(string Name,string[] Columns,int Limit);

    /// <summary>後ろの空白の違いを区別する比べ方。SQL Server には無い。</summary>
    internal static bool KeepsSpaces(DatabaseType type)=>
        type.Kind==DatabaseTypeKind.String&&type.Collation is{} name&&(name.Equals("Ordinal",StringComparison.OrdinalIgnoreCase)||name.EndsWith("_NOPAD",StringComparison.OrdinalIgnoreCase));
    private static bool HasNoLength(DatabaseType type)=>SqlServerSchemaScript.TypeText(type).EndsWith("(max)",StringComparison.Ordinal);
    private static IEnumerable<UniqueKey> UniqueKeys(TableCatalog table)=>table.MemoryOptimized is not null?[]
        :new[]{table.PrimaryKey is{} primary?new UniqueKey(primary.Name,Names(primary.Columns),primary.IndexType==2?1700:900):null}.OfType<UniqueKey>()
            .Concat(table.UniqueKeys.Select(static key=>new UniqueKey(key.Name,Names(key.Columns),1700)))
            .Concat((table.AdditionalIndexes??[]).Where(static index=>index.Definition is{IsUnique:true})
                .Select(static index=>new UniqueKey(index.Name,Names(index.Definition!.Keys),index.Definition.Kind==SqlAdditionalIndexKind.Clustered?900:1700)));
    private static string[] Names(IEnumerable<KeyColumnCatalog> columns)=>[..columns.Select(static column=>column.Name)];

    /// <summary>作れないキー、索引、それを参照する外部キーを外す。作れても動きの変わるキーは知らせる。</summary>
    internal static DatabaseCatalog Fit(DatabaseCatalog catalog,List<CompatibilityIssue> issues,List<CompatibilityIssue> differences){
        var removed=new HashSet<(string Schema,string Table,string Columns)>();
        catalog=catalog with{Schemas=[..catalog.Schemas.Select(schema=>schema with{Tables=[..schema.Tables.Select(table=>Fitted(schema.Name,table))]})]};
        return removed.Count==0?catalog:catalog with{Schemas=[..catalog.Schemas.Select(schema=>schema with{Tables=[..schema.Tables.Select(table=>table with{
            ForeignKeys=[..table.ForeignKeys.Where(key=>{
                if(!removed.Contains((key.ReferencedSchema,key.ReferencedTable,Set(key.Columns.Select(static pair=>pair.ReferencedColumn))))){return true;}
                issues.Add(new(CompatibilityObjectKind.Constraint,schema.Name,table.Name,null,"EXCLUDED_FOREIGN_KEY",
                    $"参照先 {key.ReferencedSchema}.{key.ReferencedTable} のキーを作れないため、外部キー {key.Name} を作れません。",[]));
                return false;
            })]
        })]})]};

        TableCatalog Fitted(string schema,TableCatalog table){
            var unlimited=table.Columns.Where(static column=>column.ComputedDefinition is null&&HasNoLength(column.Type)).Select(static column=>column.Name).ToHashSet(StringComparer.Ordinal);
            var spaced=table.Columns.Where(static column=>KeepsSpaces(column.Type)).Select(static column=>column.Name).ToHashSet(StringComparer.Ordinal);
            foreach(var column in table.Columns.Where(static column=>KeepsSpaces(column.Type)&&!column.Type.SqlTypeName!.StartsWith('n'))){
                issues.Add(new(CompatibilityObjectKind.Table,schema,table.Name,column.Name,"COLUMN_COLLATION",$"型 {column.Type.SqlTypeName} と比べ方 {column.Type.Collation} の組み合わせは、SQL Server にありません。nvarchar にしてください。",[]));
            }
            if(unlimited.Count==0&&spaced.Count==0||table.MemoryOptimized is not null){return table;}
            var keys=UniqueKeys(table).ToArray();
            foreach(var key in keys.Where(key=>key.Columns.Any(unlimited.Contains))){
                issues.Add(new(CompatibilityObjectKind.Constraint,schema,table.Name,null,"EXCLUDED_KEY",$"キー {key.Name} を作れません。"+NoLength,[]));
                if(!keys.Any(other=>!other.Columns.Any(unlimited.Contains)&&Set(other.Columns)==Set(key.Columns))){removed.Add((schema,table.Name,Set(key.Columns)));}
            }
            foreach(var key in keys.Where(key=>!key.Columns.Any(unlimited.Contains)&&key.Columns.Any(spaced.Contains))){
                Differ("KEY_SPACES",$"キー {key.Name} には、後ろの空白だけが違う値を2つ入れられません。"+NotTrimmed);
            }
            foreach(var key in table.ForeignKeys.Where(key=>key.Columns.Any(pair=>spaced.Contains(pair.Column)))){
                Differ("FOREIGN_KEY_SPACES",$"外部キー {key.Name} は、後ろの空白だけが参照先と違う行も受け入れます。"+NotTrimmed);
            }
            foreach(var name in table.SecondaryIndexes.Where(index=>unlimited.Contains(index.Column)).Select(static index=>index.Name)
                .Concat((table.AdditionalIndexes??[]).Where(index=>index.Definition is{IsUnique:false}&&Unlimited(index)).Select(static index=>index.Name)).Distinct(StringComparer.Ordinal)){
                Differ("INDEX_LENGTH",$"索引 {name} は作りません。答えは変わりませんが、検索が遅くなることがあります。"+NoLength);
            }
            var types=table.Columns.Where(column=>spaced.Contains(column.Name)).ToDictionary(static column=>column.Name,static column=>column.Type.Collation!,StringComparer.Ordinal);
            foreach(var column in table.Columns.Where(column=>column.ComputedExpression is{} computed&&Compares(computed,types))){
                issues.Add(new(CompatibilityObjectKind.Column,schema,table.Name,column.Name,"COMPUTED_SPACES","計算列の中の文字の比較を、SQL Server の形で書けません。"+NotTrimmed,[]));
            }
            return table with{
                CheckConstraints=[..table.CheckConstraints.Select(check=>{
                    if(spaced.Count==0||check.Expression is not{} expression){return check;}
                    if(Condition(expression,types) is{} condition){return check with{Definition=condition};}
                    issues.Add(new(CompatibilityObjectKind.Constraint,schema,table.Name,check.Name,"CHECK_SPACES",$"CHECK {check.Name} の文字の比較を、SQL Server の形で書けません。"+NotTrimmed,[]));
                    return check;
                })],
                PrimaryKey=table.PrimaryKey is{} primary&&primary.Columns.Any(column=>unlimited.Contains(column.Name))?null:table.PrimaryKey,
                UniqueKeys=[..table.UniqueKeys.Where(key=>!key.Columns.Any(column=>unlimited.Contains(column.Name)))],
                SecondaryIndexes=[..table.SecondaryIndexes.Where(index=>!unlimited.Contains(index.Column))],
                AdditionalIndexes=table.AdditionalIndexes?.Where(index=>!Unlimited(index)).ToArray()
            };

            bool Unlimited(SqlAdditionalIndex index)=>index.Definition?.Keys.Any(key=>unlimited.Contains(key.Name))==true;
            void Differ(string code,string text)=>differences.Add(new(CompatibilityObjectKind.Constraint,schema,table.Name,null,code,text,[]));
        }
        static string Set(IEnumerable<string> columns)=>string.Join('\0',columns.Order(StringComparer.Ordinal));
    }

    /// <summary>CHECK の条件。後ろの空白の違いを区別する列との比較は、長さなども比べる。同じ意味に書けなければ null。</summary>
    private static string? Condition(SqlServerConstraintExpression expression,IReadOnlyDictionary<string,string> collations){
        switch(expression){
            case{Operation:SqlConstraintOperation.And or SqlConstraintOperation.Or,Left:{} first,Right:{} second}:
                return Condition(first,collations) is{} one&&Condition(second,collations) is{} two?"("+one+SqlServerConstraintExpression.Operator(expression.Operation)+two+")":null;
            case{Operation:SqlConstraintOperation.Equal or SqlConstraintOperation.NotEqual or SqlConstraintOperation.Less or SqlConstraintOperation.LessOrEqual
                or SqlConstraintOperation.Greater or SqlConstraintOperation.GreaterOrEqual,Left:{} left,Right:{} right}:
                if(Compares(left,collations)||Compares(right,collations)){return null;}
                var used=Texts(left,collations).Concat(Texts(right,collations)).ToArray();
                if(used.Length==0){return expression.ToSql();}
                if(used.Any(static name=>!name.Equals("Ordinal",StringComparison.OrdinalIgnoreCase))){return null;}
                var (a,b)=(left.ToSql(),right.ToSql());
                if(expression.Operation is SqlConstraintOperation.Equal or SqlConstraintOperation.NotEqual){
                    return (expression.Operation==SqlConstraintOperation.NotEqual?"(NOT ":"(")+$"({a}={b} AND DATALENGTH({a})=DATALENGTH({b})))";
                }
                return $"((CONVERT(nvarchar(max),{a})+NCHAR(0)){SqlServerConstraintExpression.Operator(expression.Operation)}(CONVERT(nvarchar(max),{b})+NCHAR(0)))";
            default:return Compares(expression,collations)?null:expression.ToSql();
        }
    }
    // 式の中に、後ろの空白の違いを区別する文字の比較があるか。
    private static bool Compares(SqlServerConstraintExpression expression,IReadOnlyDictionary<string,string> collations)=>
        expression is{Operation:SqlConstraintOperation.Equal or SqlConstraintOperation.NotEqual or SqlConstraintOperation.Less or SqlConstraintOperation.LessOrEqual
                or SqlConstraintOperation.Greater or SqlConstraintOperation.GreaterOrEqual,Left:{} left,Right:{} right}&&Texts(left,collations).Concat(Texts(right,collations)).Any()
            ||new[]{expression.Left,expression.Right,expression.Alternative}.OfType<SqlServerConstraintExpression>().Concat(expression.Arguments??[]).Any(item=>Compares(item,collations));
    // 式が文字の値なら、その元になる列の比べ方。
    private static IEnumerable<string> Texts(SqlServerConstraintExpression expression,IReadOnlyDictionary<string,string> collations)=>expression switch{
        {Operation:SqlConstraintOperation.Column,Column:{} name}=>collations.TryGetValue(name,out var collation)?[collation]:[],
        {Operation:SqlConstraintOperation.Upper or SqlConstraintOperation.Replicate or SqlConstraintOperation.ConvertNVarChar,Left:{} value}=>Texts(value,collations),
        {Operation:SqlConstraintOperation.ReplaceNull or SqlConstraintOperation.Add,Left:{} left,Right:{} right}=>Texts(left,collations).Concat(Texts(right,collations)),
        {Operation:SqlConstraintOperation.Conditional,Right:{} matched,Alternative:{} alternative}=>Texts(matched,collations).Concat(Texts(alternative,collations)),
        {Operation:SqlConstraintOperation.Concat,Arguments:{} parts}=>parts.SelectMany(part=>Texts(part,collations)),
        _=>[]
    };

    /// <summary>今ある行を読み、SQL Server のキーに入れられない行を探す。</summary>
    /// <param name="read">DB の読み取りの入口。</param>
    /// <param name="table">書き出す表。</param>
    /// <param name="definition"><see cref="Fit"/> を通した後の、表の定義。</param>
    /// <param name="token">取り消し。</param>
    internal static IEnumerable<string> Problems(IDisposable read,ExportTable table,TableCatalog definition,CancellationToken token){
        var types=definition.Columns.ToDictionary(static column=>column.Name,static column=>column.Type,StringComparer.Ordinal);
        foreach(var key in UniqueKeys(definition)){
            var spaced=key.Columns.Any(name=>KeepsSpaces(types[name]));
            var wide=key.Columns.Sum(name=>types[name] is{MaximumLength:{} length} type?type.SqlTypeName is "nvarchar" or "nchar"?length*2L:length:16L)>key.Limit;
            if(!spaced&&!wide){continue;}
            var columns=key.Columns.Select(name=>table.Columns.Single(column=>column.Name==name)).ToArray();
            var rules=columns.Select(column=>KeepsSpaces(types[column.Name])?SqlCollation.Get(types[column.Name].Collation!):null).ToArray();
            // 元のキーで違う行が重なるのは、どちらかの値の後ろに空白があるときだけ。その値だけを覚える。
            var suspects=new Dictionary<string,int>(StringComparer.Ordinal);
            var large=0L;
            using(var rows=Rows()){
                while(rows.Read()){
                    token.ThrowIfCancellationRequested();
                    if(wide&&Enumerable.Range(0,columns.Length).Sum(index=>Size(rows.GetValue(index)))>key.Limit){large++;}
                    if(Enumerable.Range(0,columns.Length).Any(index=>rules[index] is not null&&rows.GetValue(index) is string text
                        &&text.EndsWith(' '))){suspects[Key(rows)]=0;}
                }
            }
            if(large>0){yield return $"{key.Name}: 値が長すぎて、SQL Server のキーに入りません。キーの1件は {key.Limit} バイトまでです({large} 行)。";}
            if(suspects.Count==0){continue;}
            using(var rows=Rows()){
                while(rows.Read()){
                    token.ThrowIfCancellationRequested();
                    var value=Key(rows);
                    if(suspects.TryGetValue(value,out var count)){suspects[value]=count+1;}
                }
            }
            if(suspects.Values.Where(static count=>count>1).Sum() is>0 and var same){yield return $"{key.Name}: SQL Server では同じとみなされる値が重なっていて、キーを作れません({same} 行)。"+NotTrimmed;}

            ExportRowReader Rows()=>new(ExportRowReader.Rows(read,table.ObjectName),columns,null,table.Schema+"."+table.Name);
            string Key(ExportRowReader rows){
                var text=new StringBuilder();
                for(var index=0;index<columns.Length;index++){
                    var value=rows.GetValue(index);
                    var part=value is DBNull?"":value is string words&&rules[index] is{} rule?"="+rule.GroupKey(words.TrimEnd(' ')):value is byte[] bytes?"="+Convert.ToHexString(bytes)
                        :FormattableString.Invariant($"={(value is DateTime or DateTimeOffset?((IFormattable)value).ToString("O",null):value)}");
                    text.Append(part.Length).Append(':').Append(part);
                }
                return text.ToString();
            }
        }
        static long Size(object value)=>value switch{
            DBNull=>0,
            string text=>text.Length*2L,
            byte[] bytes=>bytes.Length,
            _=>16
        };
    }
}
