using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Seamless.Database.SqlServer;

/// <summary>T-SQL を書く。書いた定義は、もう一度取り込むと同じ C# になる。</summary>
/// <param name="allowTemporalRestore">過去の行を読む指定を書いてよいか。</param>
/// <param name="source">列の型。ほかの製品から取り込んだ DB で、後ろの空白の違いを区別する文字を見分けるために使う。</param>
internal sealed partial class SqlServerWriter(bool allowTemporalRestore=false,NativeTypeSource? source=null):SqlWriter{
    internal override string Quote(string name){
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return SqlServerSchemaScript.Quote(name);
    }
    // スキーマの名前が空なら、手続きの中だけの表(@t か #t)。
    internal override string Relation(string schema,string name)=>schema.Length!=0?this.Quote(schema)+"."+this.Quote(name)
        :name.StartsWith('@')&&name.AsSpan(1).IndexOfAny(" []();,'\"")<0?name:this.Quote(name);
    // まとめたキーの式と、選ぶ値に書く形。まとめるときに比べ方を付けたキーだけが入る。
    private Dictionary<string,string>? groupKeys;
    private protected override string Expression(NativeExpression expression,string? qualifier=null){
        if(expression is NativeLocalExpression local){expression=local.Expression;}
        var text=expression is NativeGroupedAggregate or NativeScalarQuery or NativeSqlOperator{Operator:"GroupCollation"}
            ?this.WithGroupKeys(null,()=>base.Expression(expression,qualifier)):base.Expression(expression,qualifier);
        return this.groupKeys?.GetValueOrDefault(text)??text;
    }
    private T WithGroupKeys<T>(Dictionary<string,string>? keys,Func<T> write){
        var enclosing=this.groupKeys;
        this.groupKeys=keys;
        try{return write();}finally{this.groupKeys=enclosing;}
    }
    private protected override string GroupKey(NativeExpression key){
        var text=this.Expression(key);
        // GROUP BY は後ろの空白の違いを無視する。長さも比べると、同じ文字だけがまとまる。
        return this.OrdinalKey(key,"まとめる") is{} value?text+",DATALENGTH("+this.Expression(value)+")":text;
    }
    // 長さと組にしないと、文字だけでまとめた小計の行が増える。
    private protected override string RollupKey(NativeExpression key)=>this.OrdinalKey(key,"まとめる") is null?this.GroupKey(key):"("+this.GroupKey(key)+")";
    private protected override string GroupValue(NativeExpression expression,NativeGroup? group){
        if(group is null){return base.GroupValue(expression,group);}
        var keys=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var key in group.Keys){
            if(key is NativeSqlOperator{Operator:"GroupCollation",Operands:[var value,_]}){keys[this.Expression(value)]=this.Expression(key);}
        }
        return this.WithGroupKeys(keys,()=>this.Expression(expression));
    }
    // PARTITION BY も後ろの空白の違いを無視するので、長さでも分ける。
    private protected override string PartitionKey(NativeExpression key,string? qualifier)=>
        this.Expression(key,qualifier)+(this.OrdinalKey(key,"組に分ける") is{} value?",DATALENGTH("+this.Expression(value,qualifier)+")":"");
    private protected override string Aggregate(string function,NativeExpression? operand,string text,bool distinct)=>
        operand is not null&&(distinct||function is "MIN" or "MAX")&&this.OrdinalKey(operand,"集約する") is not null
            ?throw new NotSupportedException("後ろの空白の違いを区別する集約(MIN、MAX、重複を除く集約)は、SQL Server の形で書けません。"):base.Aggregate(function,operand,text,distinct);
    // = も後ろの空白の違いを無視するので、長さも比べる。Ordinal のキーは、先に nvarchar へそろえてある。
    private protected override string KeyEquals(NativeJoinKey key,string left,string right)=>
        this.OrdinalKey(key.Left,"結合する") is null&&this.OrdinalKey(key.Right,"結合する") is null?base.KeyEquals(key,left,right)
            :"("+base.KeyEquals(key,left,right)+" AND DATALENGTH("+left+")=DATALENGTH("+right+"))";
    // Ordinal で比べるキーの、比べ方を付ける前の値。
    private NativeExpression? OrdinalKey(NativeExpression key,string purpose)=>
        key is NativeSqlOperator{Operator:"GroupCollation"} collated?collated.Operands is [var value,NativeConstantExpression{Value:"Ordinal"}]?value:null
            :!this.Keeps(key)?null:this.IsOrdinal(this.types!.Get(key))?key:throw NotPadded(purpose);
    // SQL Server での照合順序の名前。varchar のまま BIN2 にすると、文字コードが変わって文字が失われるので、先に nvarchar へ変える。
    private static string Collation(string name){
        if(name=="Ordinal"){return "Latin1_General_100_BIN2";}
        RequirePadded(name);
        return name;
    }
    private static void RequirePadded(string name){
        if(name=="Ordinal"||name.EndsWith("_NOPAD",StringComparison.OrdinalIgnoreCase)){throw new NotSupportedException("後ろの空白の違いを区別する照合順序は、SQL Server にありません。 "+name);}
    }
    internal override IEnumerable<string> Schemas(IEnumerable<string> names)=>names.Where(static name=>name!="dbo").Select(name=>
        "IF SCHEMA_ID("+this.Literal(name)+") IS NULL EXEC(N'CREATE SCHEMA "+this.Quote(name).Replace("'","''",StringComparison.Ordinal)+"');");
    private protected override bool Supports(SqlFeature feature)=>true;
    private protected override string Parameter(string name)=>"@"+name;
    private protected override (string Before,string After) RowLimit(string count,bool percent)=>("TOP ("+count+") "+(percent?"PERCENT ":""),"");
    private protected override string CountFunction(bool big)=>big?"COUNT_BIG":"COUNT";
    private protected override string SystemTime(NativeExpression time)=>allowTemporalRestore?" FOR SYSTEM_TIME AS OF "+this.Expression(time):base.SystemTime(time);
    // varchar のままでは、COLLATE で文字コードが変わって文字が失われ、長さも nvarchar の半分になる。先に nvarchar へそろえる。
    private protected override string SameText(string left,string right){
        left=Unicode(left);
        right=Unicode(right);
        return "("+left+" COLLATE Latin1_General_100_BIN2 = "+right+" COLLATE Latin1_General_100_BIN2 AND DATALENGTH("+left+")=DATALENGTH("+right+"))";

        static string Unicode(string text)=>text.StartsWith("N'",StringComparison.Ordinal)?text:"CONVERT(nvarchar(max),"+text+")";
    }
    internal override string Type(string type,int? capacity=null){
        if(capacity is not null){return "nvarchar("+capacity.Value.ToString(CultureInfo.InvariantCulture)+")";}
        switch(type){
            case "System.Boolean":
            case "Seamless.Database.SqlServer.Types.Bit":return "bit";
            case "System.Byte":return "tinyint";
            case "System.SByte":return "smallint";
            case "System.Int16":return "smallint";
            case "System.UInt16":return "int";
            case "System.Int32":return "int";
            case "System.UInt32":return "bigint";
            case "System.Int64":return "bigint";
            case "System.UInt64":return "decimal(20,0)";
            case "System.String":return "nvarchar(max)";
            case "System.Char":return "nchar(1)";
            case "System.Byte[]":return "varbinary(max)";
            case "System.Guid":return "uniqueidentifier";
            default:throw new NotSupportedException("An exact native SQL representation is not implemented for "+type+". Native precision is not reduced automatically.");
        }
    }
    internal override string Literal(object? value){
        if(value is null){return "NULL";}
        if(value is string text){
            return "N'"+text.Replace("'","''",StringComparison.Ordinal)+"'";
        }
        if(value is bool boolean){if(boolean){return "1";}return "0";}
        if(value is char character){return this.Literal(character.ToString());}
        if(value is byte or sbyte or short or ushort or int or uint or long or ulong){return Convert.ToString(value,CultureInfo.InvariantCulture)!;}
        if(value is decimal decimalValue){return decimalValue.ToString(CultureInfo.InvariantCulture);}
        if(value is float single&&float.IsFinite(single)){return "CONVERT(real,'"+single.ToString("R",CultureInfo.InvariantCulture)+"')";}
        if(value is double @double&&double.IsFinite(@double)){var digits=@double.ToString("R",CultureInfo.InvariantCulture);return digits.Contains('E',StringComparison.Ordinal)?digits:digits+"E0";}
        throw new NotSupportedException("Exact SQL literal conversion is not implemented for "+value.GetType());
    }
    private protected override string? Equal(NativeBinaryExpression binary,string left,string right){
        if(binary.OrdinalText||binary.Operator is not("==" or "!=")||binary.Left is NativeConstantExpression{Value:null}||binary.Right is NativeConstantExpression{Value:null}
            ||binary.Text is not{IgnoresTrailingSpaces:false,Collation:"Latin1_General_100_BIN2"}){return null;}
        var same=this.SameText(left,right);
        return binary.Operator=="=="?same:"(NOT "+same+")";
    }
    private protected override void Compare(NativeBinaryExpression binary,ref string left,ref string right){
        if(binary is{SqlCollation:null,Text:null,OrdinalText:false}&&(this.Keeps(binary.Left)||this.Keeps(binary.Right))){throw NotPadded("比べる");}
        if(binary.SqlCollation is{} collation){
            RequirePadded(collation);
            if(!Regex.IsMatch(collation,@"\A[A-Za-z0-9_]+\z",RegexOptions.CultureInvariant)){
                throw new NotSupportedException("文字列比較の SQL Server 照合順序を復元できません。");
            }
            left+=" COLLATE "+collation;
            right+=" COLLATE "+collation;
        }
        if(binary.Text is{} rule){
            if(!rule.IgnoresTrailingSpaces){throw new NotSupportedException("SQL Server の文字の比較は、後ろの空白の違いを無視します。比べる値の両方に TrimEnd(' ') を付けてください。");}
            if(rule.Collation is{} name){
                if(!Regex.IsMatch(name,@"\A[A-Za-z0-9_]+\z",RegexOptions.CultureInvariant)){throw new NotSupportedException("文字列比較の SQL Server 照合順序を復元できません。");}
                left+=" COLLATE "+name;
            }
        }
    }
    private protected override string Conversion(NativeSqlConversion conversion,string? qualifier){
            if(!ConversionType.IsMatch(conversion.Type)){
                throw new NotSupportedException("SQL の型変換を復元できません。");
            }
            var style=conversion.Style is{} number?","+number.ToString(CultureInfo.InvariantCulture):"";
            return "CONVERT("+conversion.Type+","+this.Expression(conversion.Operand,qualifier)+style+")";
    }
    private protected override (string Sql,string[] Columns) XmlApply(string sql,string[] columns,ImmutableArray<NativeQueryStage> stages,ref int index){
        var left=this.RowAlias("xmldoc");
        var from=" FROM ("+sql+") AS "+left;
        var previous=this.appliedColumns;
        this.appliedColumns=columns.ToDictionary(static column=>column,column=>left+"."+this.Quote(column),StringComparer.Ordinal);
        var predicates=new List<string>();
        var node=this.Quote("Node");
        try{
            for(;index<stages.Length;index++){
                switch(stages[index]){
                    case NativeXmlApply apply when this.appliedColumns.TryGetValue(apply.Column,out var document):
                        var alias=this.RowAlias("xmlnode"+index.ToString(CultureInfo.InvariantCulture));
                        from+=(apply.IsOuter?" OUTER APPLY ":" CROSS APPLY ")+document+".nodes("+this.Literal(apply.Query)+") AS "+alias+"("+node+")";
                        this.appliedColumns=this.appliedColumns.ToDictionary(static pair=>"Item1."+pair.Key,static pair=>pair.Value,StringComparer.Ordinal);
                        this.appliedColumns.Add("Item2.Item1",alias+"."+node);
                        break;
                    case NativeFilter filter:
                        predicates.Add(this.Expression(filter.Predicate));
                        break;
                    case NativeSelect select:
                        var projection=string.Join(",",select.Columns.Select(column=>this.Expression(column.Expression)+" AS "+this.Quote(column.Name)));
                        var where=predicates.Count==0?"":" WHERE "+string.Join(" AND ",predicates);
                        return ("SELECT "+projection+from+where,select.Columns.Select(static column=>column.Name).ToArray());
                    default:throw new NotSupportedException("XML APPLY の節は同じ問い合わせ内の射影で評価する必要があります。");
                }
            }
            throw new NotSupportedException("XML APPLY の結果の射影がありません。");
        }finally{this.appliedColumns=previous;}
    }
    internal override IReadOnlyList<string> Object(NativeQueryDefinition definition,IEnumerable<NativeQueryDefinition> queries){
        if(Dedicated(definition,queries) is{} dedicated){return [dedicated];}
        var writer=new SqlServerWriter(definition is{IsProcedure:true,ExecuteAsOwner:true},source){tableTypes=this.tableTypes};
        if(definition.TableFunction is{} function){return [writer.TableFunction(definition,function)];}
        return writer.Routine(definition,writer.SelectOf(definition));
    }
    /// <summary>SQL Server にしか無い機能を使う専用の手続き。それ以外は null。</summary>
    internal static string? Dedicated(NativeQueryDefinition definition,IEnumerable<NativeQueryDefinition> queries){
        if(definition.TemporalChanges is{} temporal){return temporal.ToSql(definition.Schema,definition.Name);}
        if(definition.SequenceMaintenance is{} sequence){return sequence.ToSql(definition.Schema,definition.Name);}
        if(definition.DateDimensionPopulation is{} population){return population.ToSql(definition.Schema,definition.Name);}
        if(definition.StagedDimensionMigration is{} migration){return migration.ToSql(definition.Schema,definition.Name);}
        if(definition.StagedFactMigration is{} factMigration){return factMigration.ToSql(definition.Schema,definition.Name);}
        if(definition.LineageAllocation is{} lineage){return lineage.ToSql(definition.Schema,definition.Name);}
        if(definition.EtlReseed is{} reseed){return reseed.ToSql(definition.Schema,definition.Name);}
        if(definition.PolybaseConfiguration is{} polybase){return polybase.ToSql(definition.Schema,definition.Name);}
        if(definition.PartitionedColumnstoreConfiguration is{} partition){return partition.ToSql(definition.Schema,definition.Name);}
        if(definition.TransactionPartitionMaintenance is{} transactionPartition){return transactionPartition.ToSql(definition.Schema,definition.Name);}
        if(definition.ProcedureSequence is{} procedures){return procedures.ToSql(definition.Schema,definition.Name);}
        if(definition.InMemoryConfiguration is{} inMemory){return inMemory.ToSql(definition.Schema,definition.Name);}
        if(definition.LargeSalePopulation is{} sales&&definition.Parameters is [{DefaultValue:NativeConstantExpression{Value:long estimatedRows}}]){
            return sales.ToSql(definition.Schema,definition.Name,estimatedRows);
        }
        if(definition.StockLevel is{} stockLevel){return stockLevel.ToSql(definition.Schema,definition.Name);}
        if(definition.TransactionalProcedure is{} transactional){return transactional.ToSql(definition.Schema,definition.Name,definition.Parameters);}
        if(definition.RoleMaintenance is{} role){return SqlServerRoleMaintenanceDefinition.ToSql(role,definition.Schema,definition.Name);}
        if(definition.PolicyRemoval is{} removal){return removal.ToSql(definition.Schema,definition.Name);}
        if(definition.AuditMaintenance is{} audit){return audit.ToSql(definition.Schema,definition.Name);}
        if(definition.FullTextConfiguration is{} fullText){return fullText.ToSql(definition.Schema,definition.Name);}
        if(definition.SimulationInstallation is{} installation){return installation.ToSql(definition.Schema,definition.Name);}
        if(definition.WarehouseInMemoryConfiguration is{} warehouse){return warehouse.ToSql(definition.Schema,definition.Name);}
        if(definition.PolicyApplication is{} application){
            var functions=queries.Where(query=>query.IsInlineTableFunction&&!query.ExecuteAsOwner
                &&query.Schema==application.FunctionSchema&&query.Name==application.FunctionName).Take(2).ToArray();
            if(functions is not [var predicate]){throw new NotSupportedException("行レベルセキュリティの判定関数を公開 C# から一意に解決できません。");}
            return application.ToSql(definition.Schema,definition.Name,new SqlServerWriter().Object(predicate,[]).Single());
        }
        if(definition.TemporalReactivation is{} reactivate){return reactivate.ToSql(definition.Schema,definition.Name);}
        if(definition.TemporalDeactivation is{} deactivate){return deactivate.ToSql(definition.Schema,definition.Name);}
        if(definition.SimulationCleanup is{} cleanup){return cleanup.ToSql(definition.Schema,definition.Name);}
        if(definition.ColumnstoreMaintenance is{} columnstore){return columnstore.ToSql(definition.Schema,definition.Name);}
        return null;
    }
    internal override IReadOnlyList<string> Routine(NativeQueryDefinition definition,string select){
        foreach(var parameter in definition.Parameters){
            if(parameter.TableType is{} type){this.Use(type);}
        }
        return [this.RoutineText(definition,select)];
    }
    // 表の型は、列とキーが C# の定義にあるので、手続きと一緒に作る。
    private Dictionary<(string Schema,string Name),NativeTableType> tableTypes=[];
    private void Use(NativeTableType type)=>this.tableTypes.TryAdd((type.Schema,type.Name),type);
    internal override IReadOnlyList<(string Schema,string Sql)> TableTypes=>this.tableTypes.Values
        .Select(type=>(type.Schema,"CREATE TYPE "+type.SqlName+" AS TABLE ("+string.Join(",",this.TableParts(type.Columns,type.Keys,null))+");")).ToArray();
    private string RoutineText(NativeQueryDefinition definition,string sql){
        var name=this.Relation(definition.Schema,definition.Name);
        if(!definition.ProcedureStatements.IsDefault&&definition.ProcedureOptions==SqlServerProcedureOptions.None){
            return this.StatementProcedure(definition);
        }
        if(!definition.ProcedureStatements.IsDefault){
            if(definition.Parameters is not [{IsOutput:true}]||definition.ProcedureOptions!=SqlServerProcedureOptions.NoCount){
                throw new NotSupportedException("書き込み手続きの SQL 方言または設定を復元できません。");
            }
            return this.WriteProcedure(name,definition.Parameters[0],definition.ProcedureStatements);
        }
        var parameters=string.Join(",",definition.Parameters.Select(this.ProcedureParameter));
        var noCount=!definition.IsProcedure||definition.ProcedureOptions.HasFlag(SqlServerProcedureOptions.NoCount)?"SET NOCOUNT ON; ":"";
        if(definition.Query.RecursiveCte is{} recursive){
            if(!definition.IsProcedure||definition.SqlRowCount is not null||definition.ExecuteAsOwner
                ||definition.Assignment is not null||definition.EmptyResultCheck is not null){
                throw new NotSupportedException("この再帰 CTE 手続きの SQL 方言または実行設定を復元できません。");
            }
            return "CREATE PROCEDURE "+name+(parameters.Length==0?"":" "+parameters)+" AS BEGIN "+noCount+";"+this.RecursiveDefinition(recursive)+" "+sql
                +" OPTION (MAXRECURSION "+recursive.MaxRecursion.ToString(CultureInfo.InvariantCulture)+"); END;";
        }
        if(!definition.ProcedurePrints.IsDefault){
            var prints=string.Concat(definition.ProcedurePrints.Select(value=>"PRINT "+this.Expression(value)+"; "));
            return "CREATE PROCEDURE "+name+" AS BEGIN "+noCount+prints+"RETURN 0; END;";
        }
        if(definition.IsInlineTableFunction){
            if(definition.IsNativeTableFunction&&!definition.IsSchemaBound||definition.Query.Stages.Any(static stage=>stage is NativeOrder)){
                throw new NotSupportedException("インラインテーブル値関数の SQL 方言または行順序を復元できません。");
            }
            var binding=definition.IsNativeTableFunction?" WITH SCHEMABINDING, NATIVE_COMPILATION":definition.IsSchemaBound?" WITH SCHEMABINDING":"";
            return $"CREATE FUNCTION {name} ({parameters}) RETURNS TABLE{binding} AS RETURN ({sql});";
        }
        if(definition.IsView){return this.View(name,definition,sql);}
        if(parameters.Length>0){name+=" "+parameters;}
        var settings=definition.SqlRowCount is{} count?"SET ROWCOUNT "+count.ToString(CultureInfo.InvariantCulture)+"; ":"";
        var abort=definition.ProcedureOptions.HasFlag(SqlServerProcedureOptions.XactAbort)?"SET XACT_ABORT ON; ":"";
        var status=definition.ProcedureOptions.HasFlag(SqlServerProcedureOptions.ReturnZero)?" RETURN 0;":"";
        var execution=definition.ExecuteAsOwner?" WITH EXECUTE AS OWNER":"";
        var assignment=definition.Assignment is{} edit
            ?"IF "+this.Expression(edit.Predicate)+" SET @"+edit.Parameter+" = "+this.Expression(edit.Value)+"; ":"";
        var empty=definition.EmptyResultCheck is{} check
            ?" IF @@ROWCOUNT=0 BEGIN PRINT "+this.Literal(check.Notice)+"; THROW "+this.Literal(check.Number)+","
                +this.Literal(check.Message)+","+this.Literal(check.State)+"; RETURN -1; END;":"";
        return "CREATE PROCEDURE "+name+execution+" AS BEGIN "+noCount+abort+settings+assignment+sql+";"+empty+status+" END;";
    }
    private string RecursiveDefinition(NativeRecursiveCte recursive)=>"WITH "+this.RecursiveCteName+" ("+this.ColumnList(recursive.Columns)+") AS ("
        +this.RecursiveMember(recursive.Anchor,recursive.Columns,expectSelfReference:false)+" UNION ALL "
        +this.RecursiveMember(recursive.Step,recursive.Columns,expectSelfReference:true)+")";
    private string RecursiveMember(NativeQuery query,ImmutableArray<string> expectedColumns,bool expectSelfReference){
        if(query.Stages.LastOrDefault() is not NativeSelect projection
            ||!projection.Columns.Select(static column=>column.Name).SequenceEqual(expectedColumns,StringComparer.Ordinal)
            ||expectSelfReference&&References(query)!=1){
            throw new NotSupportedException("再帰 CTE の射影列または自己参照を復元できません。");
        }
        return this.Query(query);

        // 再帰項では、派生表の中でも、GROUP BY・DISTINCT・TOP・外部結合を SQL Server が断る。開始項には、この決まりは無い。
        static int References(NativeQuery query)=>(query.RecursiveSourceColumns.IsDefault?0:1)+query.Stages.Sum(static stage=>stage switch{
            NativeFilter or NativeSelect=>0,
            NativeJoin{IsLeft:false} join=>References(join.Right),
            NativeSetOperation{Operator:"Concat"} set=>References(set.Right),
            _=>throw new NotSupportedException("再帰 CTE の再帰項に、SQL Server が断る演算があります。")
        });
    }
    private string ProcedureParameter(NativeParameter parameter){
        var name="@"+parameter.Name;
        if(!Regex.IsMatch(name,@"\A@[\p{L}_][\p{L}\p{Nd}_]*\z",RegexOptions.CultureInvariant)
            ||parameter.SqlServerName is{} original&&!string.Equals(name,original,StringComparison.Ordinal)){
            throw new NotSupportedException("SQL Server に対応する引数名がありません。 "+parameter.Name);
        }
        var type=parameter.SqlServerType??SqlRoutineSignatures.ScalarSqlType(parameter.ClrType)??this.Type(parameter.ClrType);
        if(parameter.SqlServerType is not null&&!CompatibleType(parameter.ClrType,type)&&!ConversionType.IsMatch(type)&&!TableParameterType.IsMatch(type)){
            throw Incompatible("引数 "+name,type);
        }
        var defaultValue=parameter.DefaultValue is{} value?" = "+(value.Value switch{
            // 引数の既定値には計算式を書けない。
            double number=>RealDefault(number.ToString("R",CultureInfo.InvariantCulture)),
            float number=>RealDefault(number.ToString("R",CultureInfo.InvariantCulture)),
            byte[] bytes=>"0x"+Convert.ToHexString(bytes),
            var constant=>this.Literal(constant)
        }):"";
        return name+" "+type+defaultValue+(parameter.IsOutput?" OUTPUT":"");

        static string RealDefault(string number)=>number.Contains('E',StringComparison.Ordinal)?number:number+"E0";
    }
    private string WriteProcedure(string name,NativeParameter parameter,ImmutableArray<NativeScalarStatement> statements){
        var body=new StringBuilder($"CREATE PROCEDURE {name} {this.ProcedureParameter(parameter)} AS BEGIN SET NOCOUNT ON;\n");
        var line=2;
        foreach(var statement in statements){Append(statement);}
        return body.Append("END;").ToString();

        void Write(string sql){body.Append(sql).Append('\n');line+=sql.Count(static character=>character=='\n')+1;}
        void Append(NativeScalarStatement statement){
            if(statement is NativeProcedureTry guarded){
                Write("BEGIN TRY");
                foreach(var child in guarded.Body){
                    if(child.Line<line){throw new NotSupportedException("TRY 内のエラー行番号を保持できません。");}
                    body.Append('\n',child.Line-line);
                    line=child.Line;
                    Append(child.Statement);
                }
                Write("END TRY BEGIN CATCH");
                foreach(var child in guarded.Catch){Append(child);}
                Write("END CATCH");
                return;
            }
            Write(this.ScalarStatement(statement));
        }
    }
    private static bool CompatibleType(string clrType,string type)=>clrType switch{
            "System.String"=>type=="sysname"||Regex.IsMatch(type,@"\A(n?varchar|n?char)\(([1-9][0-9]{0,3}|max)\)\z",RegexOptions.CultureInvariant),
            "System.DateTime"=>type is "datetime" or "smalldatetime" or "datetime2"
                ||Regex.IsMatch(type,@"\Adatetime2\([0-7]\)\z",RegexOptions.CultureInvariant),
            "System.DateOnly"=>type=="date",
            "System.TimeOnly"=>type=="time"||Regex.IsMatch(type,@"\Atime\([0-7]\)\z",RegexOptions.CultureInvariant),
            "Seamless.Database.SqlServer.Types.Bit"=>type=="bit",
            "System.Int32"=>type=="int",
            "System.Int64"=>type=="bigint",
            "System.Int16"=>type=="smallint",
            "System.Byte"=>type=="tinyint",
            "System.Decimal"=>type is "money" or "smallmoney"||CompatibleDecimal(type),
            _=>false
    };
    private static bool CompatibleDecimal(string type){
        var match=Regex.Match(type,@"\A(?:decimal|numeric)\(([1-9][0-9]?),([0-9]|[1-9][0-9])\)\z",RegexOptions.CultureInvariant);
        if(!match.Success){return false;}
        var precision=int.Parse(match.Groups[1].ValueSpan,CultureInfo.InvariantCulture);
        var scale=int.Parse(match.Groups[2].ValueSpan,CultureInfo.InvariantCulture);
        // CLR decimal で宣言された SQL 型の全範囲を表現できる精度だけを許可する。
        return precision<=28&&scale<=precision;
    }
    private static NotSupportedException Incompatible(string place,string type)=>new(place+(type.StartsWith("decimal(",StringComparison.Ordinal)||type.StartsWith("numeric(",StringComparison.Ordinal)
        ?$"の型 {type} は、C# の decimal で全部の値を表せません。28 桁までの型に変えてください。"
        :$"の C# の型と SQL Server の型 {type} を照合できません。"));
    internal override IReadOnlyList<string> Scalar(NativeScalarFunction function)=>[this.ScalarText(function)];
    private string ScalarText(NativeScalarFunction function){
        if(!CompatibleType(function.ReturnClrType,function.ReturnSqlType)){
            throw Incompatible("戻り値",function.ReturnSqlType);
        }
        if(function.DiagramFlags is{} diagram){return diagram.ToSql(function.Schema,function.Name);}
        if(function.NativeSnapshotLanguage is{} language){
            if(!function.IsSchemaBound||function.ExecuteAsOwner||!function.Statements.IsEmpty||language.Length is <1 or >128){
                throw new NotSupportedException("ネイティブ関数のアトミックブロックを復元できません。");
            }
            var literal=this.Expression(new NativeConstantExpression(language));
            return $"CREATE FUNCTION {this.Relation(function.Schema,function.Name)} ({string.Join(",",function.Parameters.Select(this.ProcedureParameter))}) "
                +$"RETURNS {function.ReturnSqlType} WITH NATIVE_COMPILATION, SCHEMABINDING AS "
                +$"BEGIN ATOMIC WITH (TRANSACTION ISOLATION LEVEL = SNAPSHOT, LANGUAGE = {literal}) RETURN {this.Expression(function.Result)}; END;";
        }
        var execution=(function.IsSchemaBound,function.ExecuteAsOwner) switch{
            (true,true)=>" WITH SCHEMABINDING, EXECUTE AS OWNER",
            (true,false)=>" WITH SCHEMABINDING",
            (false,true)=>" WITH EXECUTE AS OWNER",
            _=>""
        };
        var head=$"CREATE FUNCTION {this.Relation(function.Schema,function.Name)} ({string.Join(",",function.Parameters.Select(this.ProcedureParameter))}) "
            +$"RETURNS {function.ReturnSqlType}{execution} AS";
        if(function.Statements.Any(static statement=>statement is NativeProcedureDeclare||HasFlow(statement))){
            var text=new ProcedureText();
            text.Add(head);
            text.Add("BEGIN");
            this.Block(text,function.Statements.Add(new NativeScalarReturn(function.Result)));
            text.Add("END;");
            return text.ToString();
        }
        return $"{head} BEGIN {string.Concat(function.Statements.Select(this.ScalarStatement))}RETURN {this.Expression(function.Result)}; END;";
    }
    // 途中の RETURN か、くり返しを含む文。
    private static bool HasFlow(NativeScalarStatement statement)=>statement is NativeProcedureWhile or NativeScalarReturn
        ||statement is NativeScalarIf branch&&branch.WhenTrue.Concat(branch.WhenFalse).Any(HasFlow);
    internal string TableFunction(NativeQueryDefinition definition,NativeTableFunction function){
        if(function.Columns.IsEmpty||function.Columns.Any(static column=>!CompatibleType(column.ClrType,column.SqlType))){
            throw new NotSupportedException("テーブル値関数の戻り表の列型を復元できません。");
        }
        var relation=this.Relation(definition.Schema,definition.Name);
        var parameters=string.Join(",",definition.Parameters.Select(this.ProcedureParameter));
        var columns=string.Join(",",function.Columns.Select(column=>this.Quote(column.Name)+" "+column.SqlType+(column.IsNullable?" NULL":" NOT NULL")));
        var target="@__seamlessRows";
        while(definition.Parameters.Any(parameter=>string.Equals(parameter.SqlServerName,target,StringComparison.OrdinalIgnoreCase))){target+="_";}
        return $"CREATE FUNCTION {relation} ({parameters}) RETURNS {target} TABLE ({columns}) AS BEGIN "
            +string.Concat(function.Statements.Select(Statement))+" RETURN; END;";

        string Statement(NativeScalarStatement statement){
            switch(statement){
                case NativeTableFunctionInsert insert:
                    return $"INSERT INTO {target} {this.Query(insert.Query)}; ";
                case NativeScalarIf branch:
                    var sql=$"IF {this.Expression(branch.Condition)} BEGIN {string.Concat(branch.WhenTrue.Select(Statement))}END ";
                    if(!branch.WhenFalse.IsEmpty){sql+=$"ELSE BEGIN {string.Concat(branch.WhenFalse.Select(Statement))}END ";}
                    return sql;
                default:throw new NotSupportedException("戻り表へ挿入するテーブル値関数の本体を復元できません。");
            }
        }
    }
    private string ScalarStatement(NativeScalarStatement statement){
        switch(statement){
            case NativeScalarDeclare declaration when declaration.SqlType is "tinyint" or "smallint" or "int" or "bigint" or "money" or "smallmoney"
                ||CompatibleDecimal(declaration.SqlType)||Regex.IsMatch(declaration.SqlType,@"\Avarchar\([1-9][0-9]{0,3}\)\z",RegexOptions.CultureInvariant):
                return $"DECLARE @{declaration.Name} {declaration.SqlType} = {this.Expression(declaration.Initial)}; ";
            case NativeScalarSet assignment:
                return $"SET @{assignment.Name} = {this.Expression(assignment.Value)}; ";
            case NativeProcedureReturn exit:return "RETURN "+this.Literal(exit.Value)+";";
            case NativeProcedurePrint print:return "PRINT "+this.Expression(print.Value)+";";
            case NativeProcedureExecute execute:return "EXECUTE "+this.Relation(execute.Schema,execute.Name)+";";
            case NativeProcedureInsert insert:
                return "INSERT INTO "+this.Relation(insert.Schema,insert.Table)+" ("+this.ColumnList(insert.Columns)+") VALUES ("
                    +string.Join(",",insert.Values.Select(value=>this.Expression(value)))+");";
            case NativeScalarIf condition:
                var result=$"IF {this.Expression(condition.Condition)} BEGIN {string.Concat(condition.WhenTrue.Select(this.ScalarStatement))}END ";
                if(!condition.WhenFalse.IsEmpty){result+=$"ELSE BEGIN {string.Concat(condition.WhenFalse.Select(this.ScalarStatement))}END ";}
                return result;
            case NativeScalarSelectAssignment select:
                var source=this.Query(select.Query,out var columns);
                if(columns.Length!=select.Targets.Length){throw new NotSupportedException("SELECT の結果列と代入先の数が一致しません。");}
                var assignments=select.Targets.Select((target,index)=>"@"+target+" = [assignment]."+this.Quote(columns[index]));
                return "SELECT "+string.Join(",",assignments)+" FROM ("+source+") AS [assignment]; ";
            default:throw new NotSupportedException("スカラー関数の本体を SQL Server の文へ変換できません。");
        }
    }
    // SQL Server は -2*a を -(2*a) と読むので、途中の値が型の範囲を超えることがある。
    private static string Signed(string value)=>value.StartsWith('-')?"("+value+")":value;
    private protected override string Operator(NativeSqlOperator expression,string? qualifier){
        // 行があるかどうかだけを見るので、列は要らない。
        if(expression is{Operator:"Exists",Operands:[NativeScalarQuery{Query:{VisibleResultColumns:null,RecursiveCte:null} rows} exists]}
            &&rows.Stages.LastOrDefault() is null or NativeFilter or NativeJoin or NativeSelect&&rows.Stages.All(static stage=>stage is NativeFilter or NativeJoin or NativeSelect)){
            expression=expression with{Operands=[exists with{Query=rows with{Stages=[..rows.Stages.Where((stage,index)=>stage is not NativeSelect||index<rows.Stages.Length-1),
                new NativeSelect([new("Value",new NativeConstantExpression(1))])]}}]};
        }
        var args=expression.Operands.Select(operand=>this.Expression(operand,qualifier)).ToArray();
        switch(expression.Operator){
            case "Add" or "Subtract" or "Multiply" or "Divide" or "Concat" when args.Length==2:
                var symbol=expression.Operator switch{"Subtract"=>"-","Multiply"=>"*","Divide"=>"/",_=>"+"};
                return "("+(symbol is "*" or "/"?Signed(args[0]):args[0])+symbol+(symbol=="-"&&args[1].StartsWith('-')?" ":"")+args[1]+")";
            case "Round" when args.Length is 2 or 3:return "ROUND("+string.Join(",",args)+")";
            case "Substring" when args.Length==3:return "SUBSTRING("+string.Join(",",args)+")";
            case "Len" when args.Length==1:return "LEN("+args[0]+")";
            case "ConcatStrings" when args.Length is >=2 and <=254:return "CONCAT("+string.Join(",",args)+")";
            case "Replicate" when args.Length==2:return "REPLICATE("+string.Join(",",args)+")";
            case "LTrim" or "RTrim" when args.Length==1:return expression.Operator.ToUpperInvariant()+"("+args[0]+")";
            case "Replace" when args.Length==3:return "REPLACE("+string.Join(",",args)+")";
            case "Collate" when expression.Operands is [_,NativeConstantExpression{Value:string name}]
                &&Regex.IsMatch(name,@"\A[A-Za-z0-9_]+\z",RegexOptions.CultureInvariant):
                return "("+args[0]+" COLLATE "+name+")";
            case "GroupCollation" when expression.Operands is [_,NativeConstantExpression{Value:string groupCollation}]
                &&Regex.IsMatch(groupCollation,@"\A[A-Za-z0-9_]+\z",RegexOptions.CultureInvariant):
                return "("+(groupCollation=="Ordinal"?"CONVERT(nvarchar(max),"+args[0]+")":args[0])+" COLLATE "+Collation(groupCollation)+")";
            case "DataLength" when args.Length==1:return "DATALENGTH("+args[0]+")";
            case "HierarchyAncestor" when expression.Operands is [NativeColumnExpression,_]:
                return args[0]+".GetAncestor("+args[1]+")";
            case "HierarchyPath" when expression.Operands is [NativeColumnExpression]:
                return args[0]+".ToString()";
            case "XmlValue" when expression.Operands is [NativeColumnExpression,NativeConstantExpression{Value:string},NativeConstantExpression{Value:string xmlType}]
                &&(xmlType is "int" or "money" or "bit"||CompatibleDecimal(xmlType)||Regex.IsMatch(xmlType,@"\Anvarchar\((max|[1-9][0-9]{0,3})\)\z",RegexOptions.CultureInvariant)):
                return args[0]+".value("+args[1]+","+args[2]+")";
            case "XmlExist" or "XmlQuery" when expression.Operands is [NativeColumnExpression,NativeConstantExpression{Value:string}]:
                return args[0]+"."+expression.Operator[3..].ToLowerInvariant()+"("+args[1]+")";
            case "Left" or "Right" when args.Length==2:return expression.Operator.ToUpperInvariant()+"("+string.Join(",",args)+")";
            case "IsNull" when args.Length==1:return "("+args[0]+" IS NULL)";
            case "Exists" when expression.Operands is [NativeScalarQuery]:return "EXISTS "+args[0];
            case "VariantUnicodeEqual" when expression.Operands is [_,_,NativeConstantExpression{Value:string variantCollation}]
                &&Regex.IsMatch(variantCollation,@"\A[A-Za-z0-9_]+\z",RegexOptions.CultureInvariant):
                return "("+args[0]+" = CONVERT(sql_variant,"+args[1]+" COLLATE "+variantCollation+"))";
            case "BooleanValue" when args.Length==1:return "CONVERT(bit,CASE WHEN "+args[0]+" THEN 1 ELSE 0 END)";
            case "Case" when args.Length==3:return "(CASE WHEN "+args[0]+" THEN "+args[1]+" ELSE "+args[2]+" END)";
            case "IntegerSwitch" when args.Length>=3&&args.Length%2==1:
                return "(CASE "+string.Concat(Enumerable.Range(0,args.Length/2)
                    .Select(index=>"WHEN "+args[index*2]+" THEN "+args[index*2+1]+" "))+"ELSE "+args[^1]+" END)";
            case "Coalesce" when args.Length==2:return "COALESCE("+string.Join(",",args)+")";
            case "IsNullValue" when args.Length==2:return "ISNULL("+string.Join(",",args)+")";
            case "Grouping" when args.Length==1:return "GROUPING("+args[0]+")";
            case "Like" or "AnsiLike" when expression.Operands is [_,_,NativeConstantExpression{Value:null or string} likeRule,NativeConstantExpression escape]
                &&(likeRule.Value is null||Regex.IsMatch((string)likeRule.Value,@"\A[A-Za-z0-9_]+\z",RegexOptions.CultureInvariant))&&escape.Value is null or char:
                // nvarchar の LIKE は、値の後ろの空白も照合する。varchar の LIKE は、余った空白を無視する。
                var likePattern=expression.Operator=="Like"?args[1]
                    :expression.Operands[1] is NativeConstantExpression{Value:string plainPattern}&&plainPattern.All(char.IsAscii)?args[1].TrimStart('N'):"CONVERT(varchar(max),"+args[1]+")";
                // C# の列は nvarchar で書き出すので、varchar に直してから比べる。パターンの最後が % なら、後ろの空白で答えは変わらない。
                var likeValue=expression.Operator=="AnsiLike"&&expression.Operands[0] is not NativeParameterExpression
                    &&!(expression.Operands[0] is NativeSqlConversion{Type:var likeType}&&likeType.StartsWith("varchar(",StringComparison.Ordinal))
                    &&!(expression.Operands[1] is NativeConstantExpression{Value:string openPattern}&&openPattern.EndsWith('%')&&escape.Value is null)
                    ?"CONVERT(varchar(max),"+args[0]+")":args[0];
                var likeEscape=escape.Value is char escapeCharacter?" ESCAPE "+(expression.Operator=="Like"?args[3]:args[3].TrimStart('N')):"";
                var likeCollation=likeRule.Value is null?"":" COLLATE "+likeRule.Value;
                return "("+likeValue+likeCollation+" LIKE "+likePattern+likeCollation+likeEscape+")";
            // 長さがちょうど合う ASCII の定数は、そのまま varchar の定数で書ける。
            case "NonNullLiteral" when expression.Operands is [NativeSqlConversion{Style:null,Type:var sized,Operand:NativeConstantExpression{Value:string literal}},_]
                &&sized==FormattableString.Invariant($"varchar({literal.Length})")&&literal.All(char.IsAscii):
                return args[0][(args[0].IndexOf(",N'",StringComparison.Ordinal)+2)..^1];
            case "NonNullLiteral" when args.Length==2:return "ISNULL("+args[0]+","+args[1]+")";
            case "DateNameYear" when args.Length==1:return "DATENAME(year,"+args[0]+")";
            case "DateNameMonth" when args.Length==1:return "DATENAME(month,"+args[0]+")";
            case "DateNameDay" when args.Length==1:return "DATENAME(day,"+args[0]+")";
            case "DateNameIsoWeek" when args.Length==1:return "DATENAME(iso_week,"+args[0]+")";
            case "DatePartYear" when args.Length==1:return "DATEPART(year,"+args[0]+")";
            case "DatePartMonth" when args.Length==1:return "DATEPART(month,"+args[0]+")";
            case "DatePartDay" when args.Length==1:return "DATEPART(day,"+args[0]+")";
            case "DatePartIsoWeek" when args.Length==1:return "DATEPART(iso_week,"+args[0]+")";
            case "Year" or "Month" or "Day" when args.Length==1:return expression.Operator.ToUpperInvariant()+"("+args[0]+")";
            case "GetDate" when args.Length==0:return "GETDATE()";
            case "Decompress" when args.Length==1:return "DECOMPRESS("+args[0]+")";
            case "CollateUnicodeBinary" when expression.Operands is [_,NativeConstantExpression{Value:string unicodeCollation}]
                &&Regex.IsMatch(unicodeCollation,@"\A[A-Za-z0-9_]+\z",RegexOptions.CultureInvariant):
                return "("+args[0]+" COLLATE "+unicodeCollation+")";
            case "IsRoleMember" when args.Length==1:return "IS_ROLEMEMBER("+args[0]+")";
            case "IsMember" when args.Length==1:return "IS_MEMBER("+args[0]+")";
            case "SessionContext" when args.Length==1:return "SESSION_CONTEXT("+args[0]+")";
            case "UserName" when args.Length==0:return "USER_NAME()";
            case "CurrentUser" when args.Length==0:return "CURRENT_USER";
            case "TransactionState" when args.Length==0:return "XACT_STATE()";
            case "LastIdentity" when args.Length==0:return "@@IDENTITY";
            case "ErrorNumber" or "ErrorSeverity" or "ErrorState" or "ErrorProcedure" or "ErrorLine" or "ErrorMessage"
                when args.Length==0:
                return "ERROR_"+expression.Operator[5..].ToUpperInvariant()+"()";
            case "OriginalLogin" when args.Length==0:return "ORIGINAL_LOGIN()";
            case "DateDiffYear" when args.Length==2:return "DATEDIFF(year,"+string.Join(",",args)+")";
            case "DateAddMillisecond" when args.Length==2:return "DATEADD(millisecond,"+string.Join(",",args)+")";
            case "DateAddMonth" when args.Length==2:return "DATEADD(month,"+string.Join(",",args)+")";
            default:return this.StatementOperator(expression,args);
        }
    }
}
