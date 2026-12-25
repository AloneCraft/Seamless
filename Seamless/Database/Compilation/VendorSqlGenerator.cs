using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Seamless.Database.Rdbms;

namespace Seamless.Database.Compilation;

/// <summary>ネイティブの意味モデルからSQLを生成する。元SQLの定義は入力にしない。</summary>
public sealed partial class VendorSqlGenerator{
    internal static string ObjectSql(NativeQueryDefinition definition,IEnumerable<NativeQueryDefinition>? queries=null){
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
        if(definition.RoleMaintenance is{} role){return SqlServer.SqlServerRoleMaintenanceDefinition.ToSql(role,definition.Schema,definition.Name);}
        if(definition.PolicyRemoval is{} removal){return removal.ToSql(definition.Schema,definition.Name);}
        if(definition.AuditMaintenance is{} audit){return audit.ToSql(definition.Schema,definition.Name);}
        if(definition.FullTextConfiguration is{} fullText){return fullText.ToSql(definition.Schema,definition.Name);}
        if(definition.SimulationInstallation is{} installation){return installation.ToSql(definition.Schema,definition.Name);}
        if(definition.WarehouseInMemoryConfiguration is{} warehouse){return warehouse.ToSql(definition.Schema,definition.Name);}
        if(definition.PolicyApplication is{} application){
            var functions=queries?.Where(query=>query.IsInlineTableFunction&&!query.ExecuteAsOwner
                &&query.Schema==application.FunctionSchema&&query.Name==application.FunctionName).Take(2).ToArray();
            if(functions is not [var predicate]){throw new NotSupportedException("行レベルセキュリティの判定関数を公開 C# から一意に解決できません。");}
            return application.ToSql(definition.Schema,definition.Name,ObjectSql(predicate));
        }
        if(definition.TemporalReactivation is{} reactivate){return reactivate.ToSql(definition.Schema,definition.Name);}
        if(definition.TemporalDeactivation is{} deactivate){return deactivate.ToSql(definition.Schema,definition.Name);}
        if(definition.SimulationCleanup is{} cleanup){return cleanup.ToSql(definition.Schema,definition.Name);}
        if(definition.ColumnstoreMaintenance is{} columnstore){return columnstore.ToSql(definition.Schema,definition.Name);}
        var dialect=new Dialect(SqlVendor.SqlServer,allowTemporalRestore:definition is{IsProcedure:true,ExecuteAsOwner:true});
        if(definition.TableFunction is{} function){return dialect.TableFunction(definition,function);}
        return dialect.Routine(definition,definition.ProcedurePrints.IsDefault&&definition.ProcedureStatements.IsDefault?dialect.Query(definition.Query):"");
    }
    internal static string SelectSql(NativeQuery query)=>new Dialect(SqlVendor.SqlServer).Query(query);
    internal static string ScalarSql(NativeScalarFunction definition)=>new Dialect(SqlVendor.SqlServer).Scalar(definition);
    public GeneratedVendorDatabase Generate(NativeDatabaseDefinition database,SqlVendor vendor){
        ArgumentNullException.ThrowIfNull(database);
        var diagnostics=ImmutableArray.CreateBuilder<NativeDiagnostic>();
        var statements=ImmutableArray.CreateBuilder<string>();
        var available=new HashSet<NativeTable>();
        var dialect=new Dialect(vendor);
        if(vendor==SqlVendor.SqlServer){
            foreach(var schema in database.Tables.Select(t=>t.Schema).Distinct(StringComparer.Ordinal).Where(s=>s!="dbo")){
                statements.Add("IF SCHEMA_ID("+dialect.Literal(schema)+") IS NULL EXEC(N'CREATE SCHEMA "+dialect.Quote(schema).Replace("'","''",StringComparison.Ordinal)+"');");
            }
        }
        foreach(var table in database.Tables){
            try{
                var primaryKey=PrimaryKey(table,dialect,vendor);
                var columns=table.Columns.Select(c=>{
                    var nullable=" NOT NULL";if(c.IsNullable){nullable=" NULL";}
                    var storage=c is{FixedDecimalPrecision:{} precision,FixedDecimalScale:{} scale}
                        ?FormattableString.Invariant($"decimal({precision},{scale})"):dialect.Type(c.ClrType,c.LogicalMaximumLength??c.TextCapacity);
                    return "    "+dialect.Quote(c.Name)+" "+storage+nullable;
                }).ToList();
                if(primaryKey is not null){columns.Add(primaryKey);}
                statements.Add("CREATE TABLE "+dialect.Relation(table.Schema,table.Name)+" (\n"+string.Join(",\n",columns)+"\n);");
                available.Add(table);
            }catch(NotSupportedException error){diagnostics.Add(new("SQL_UNSUPPORTED_TYPE",error.Message,NativeDiagnosticSeverity.Unsupported,table.Name,null));}
        }
        var queries=ImmutableArray.CreateBuilder<GeneratedVendorQuery>();
        foreach(var query in database.Queries){
            if(query.Query.Table is{} table&&!available.Contains(table)){diagnostics.Add(new("SQL_DEPENDENCY_UNAVAILABLE","The source table could not be exported.",NativeDiagnosticSeverity.Unsupported,query.Name,query.Source));continue;}
            try{
                if(query.TransactionalProcedure is not null||query.TableFunction is not null||query.RoleMaintenance is not null||query.PolicyRemoval is not null||query.PolicyApplication is not null||query.AuditMaintenance is not null||
                    query.TemporalReactivation is not null||query.TemporalDeactivation is not null||query.SimulationCleanup is not null||query.ColumnstoreMaintenance is not null
                    ||query.TransactionPartitionMaintenance is not null||query.FullTextConfiguration is not null||query.SimulationInstallation is not null
                    ||query.WarehouseInMemoryConfiguration is not null){
                    if(vendor!=SqlVendor.SqlServer){throw new NotSupportedException("This routine can only be generated for SQL Server.");}
                    var procedure=ObjectSql(query,database.Queries);
                    queries.Add(new(query.Name,procedure,query.Parameters));
                    statements.Add(procedure);
                    continue;
                }
                var sql=query.ProcedurePrints.IsDefault&&query.ProcedureStatements.IsDefault?dialect.Query(query.Query):"";
                var routine=dialect.Routine(query,sql);
                queries.Add(new(query.Name,sql,query.Parameters));
                statements.Add(routine);
            }catch(NotSupportedException error){diagnostics.Add(new("SQL_UNSUPPORTED_QUERY",error.Message,NativeDiagnosticSeverity.Unsupported,query.Name,query.Source));}
        }
        return new(vendor,database.SourceFingerprint,string.Join("\n\n",statements),queries.ToImmutable(),diagnostics.ToImmutable()){Statements=statements.ToImmutable()};
    }

    private static string? PrimaryKey(NativeTable table,Dialect dialect,SqlVendor vendor){
        if(table.SourceFeatures is null){
            if(table.PrimaryKey.Length==0){return null;}
            return "    PRIMARY KEY ("+string.Join(",",table.PrimaryKey.Select(dialect.Quote))+")";
        }
        try{
            var options=new JsonSerializerOptions{UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow};
            using var payload=JsonDocument.Parse(table.SourceFeatures);
            var features=payload.RootElement;
            if(vendor!=SqlVendor.SqlServer||features.ValueKind!=JsonValueKind.Array||features.GetArrayLength()!=1){
                throw new NotSupportedException("Imported identity, defaults, computed columns or constraints require their exact SQL representation.");
            }
            var feature=features[0];
            if(feature.ValueKind!=JsonValueKind.Object||!feature.TryGetProperty("Kind",out var kind)
                ||kind.ValueKind!=JsonValueKind.String||kind.GetString()!="PrimaryKey"
                ||!feature.TryGetProperty("Definition",out var definition)||feature.EnumerateObject().Count()!=2){
                throw new NotSupportedException("The imported table contains unsupported constraint metadata.");
            }
            var key=definition.Deserialize<PrimaryKeyCatalog>(options);
            if(key is null||string.IsNullOrWhiteSpace(key.Name)||key.Columns is null||key.Columns.Count==0
                ||key.Columns.Any(static column=>column is null||string.IsNullOrWhiteSpace(column.Name))
                ||!key.Columns.Select(column=>column.Name).SequenceEqual(table.PrimaryKey,StringComparer.Ordinal)
                ||key.IndexType is not (null or 1 or 2)){
                throw new NotSupportedException("The imported primary key does not match the native table or its index type is unsupported.");
            }
            var name=string.Empty;
            if(!key.IsSystemNamed){name="CONSTRAINT "+dialect.Quote(key.Name)+" ";}
            var indexType=string.Empty;
            if(key.IndexType==1){indexType=" CLUSTERED";}
            if(key.IndexType==2){indexType=" NONCLUSTERED";}
            var columns=key.Columns.Select(column=>{
                var direction=" ASC";
                if(column.IsDescending){direction=" DESC";}
                return dialect.Quote(column.Name)+direction;
            });
            return "    "+name+"PRIMARY KEY"+indexType+" ("+string.Join(",",columns)+")";
        }catch(JsonException error){
            throw new NotSupportedException("The imported primary key metadata is invalid.",error);
        }
    }

    private sealed partial class Dialect(SqlVendor vendor,bool routineParameters=false,bool allowTemporalRestore=false){
        private bool Server=>vendor==SqlVendor.SqlServer;
        public string Quote(string name){ArgumentException.ThrowIfNullOrWhiteSpace(name);if(this.Server){return "["+name.Replace("]","]]",StringComparison.Ordinal)+"]";}return "`"+name.Replace("`","``",StringComparison.Ordinal)+"`";}
        public string Relation(string schema,string name){if(this.Server){return this.Quote(schema)+"."+this.Quote(name);}if(schema=="dbo"){return this.Quote(name);}return this.Quote(schema+"__"+name);}

        public string Type(string type,int?capacity=null){
            if(capacity is not null){if(this.Server){return "nvarchar("+capacity.Value.ToString(CultureInfo.InvariantCulture)+")";}return "varchar("+capacity.Value.ToString(CultureInfo.InvariantCulture)+") CHARACTER SET utf8mb4 COLLATE utf8mb4_bin";}
            switch(type){
                case "System.Boolean":
                case "Seamless.Database.SqlServer.Types.Bit":return "bit";
                case "System.Byte":return this.VendorType("tinyint","tinyint unsigned");
                case "System.SByte":return this.VendorType("smallint","tinyint");
                case "System.Int16":return "smallint";
                case "System.UInt16":return this.VendorType("int","smallint unsigned");
                case "System.Int32":return "int";
                case "System.UInt32":return this.VendorType("bigint","int unsigned");
                case "System.Int64":return "bigint";
                case "System.UInt64":return this.VendorType("decimal(20,0)","bigint unsigned");
                case "System.String":return this.VendorType("nvarchar(max)","longtext CHARACTER SET utf8mb4 COLLATE utf8mb4_bin");
                case "System.Char":return this.VendorType("nchar(1)","varchar(1) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin");
                case "System.Byte[]":return this.VendorType("varbinary(max)","longblob");
                case "System.Guid":return this.VendorType("uniqueidentifier","binary(16)");
                default:throw new NotSupportedException("An exact native SQL representation is not implemented for "+type+". Native precision is not reduced automatically.");
            }
        }

        public string Query(NativeQuery query)=>this.Query(query,out _);
        private readonly List<string> outerRows=[];
        // 外側の行の列に、表ごとの別名を付けているときの、列の書き方。
        private readonly List<Dictionary<string,string>?> outerColumns=[];
        private Dictionary<string,string>? appliedColumns;
        private const string RecursiveCteName="[__seamless_cte]";
        private string RowAlias(string name)=>this.outerRows.Count==0?name:name+this.outerRows.Count.ToString(CultureInfo.InvariantCulture);
        private string ColumnList(IEnumerable<string> columns)=>string.Join(",",columns.Select(this.Quote));

        private string Query(NativeQuery query,out string[] columns){
            string sql;
            // 表を読む部分から射影までは、入れ子にしない1つの SELECT に書く。後ろの並べ替えなどは、その外側に付ける。
            var done=query.Stages.Length;
            while(done>0&&query.Stages[done-1] is NativeOrder or NativeTake or NativeLimit or NativeSetOperation or NativeAggregate){done--;}
            if(this.Flat(query,out columns) is{} whole){return whole;}
            // 重複を除く集合演算の前では、重複を除かなくてよい。
            var kept=done>0&&done<query.Stages.Length&&query.Stages[done] is NativeSetOperation{Operator:not "Concat"}&&query.Stages[done-1] is NativeDistinct?done-1:done;
            var flat=done<query.Stages.Length&&query.VisibleResultColumns is null?this.Flat(query with{Stages=query.Stages[..kept]},out columns):null;
            if(flat is null){done=0;}
            if(flat is not null){sql=flat;}
            else if(query.Singleton is{} singleton){
                columns=["Value"];
                sql="SELECT "+this.Literal(singleton)+" AS "+this.Quote("Value");
            }else if(!query.RecursiveSourceColumns.IsDefault){
                columns=query.RecursiveSourceColumns.ToArray();
                sql="SELECT "+this.ColumnList(columns)+" FROM "+RecursiveCteName;
            }else if(query.Table is{} table){
                columns=table.Columns.Select(static column=>column.Name).ToArray();
                sql="SELECT "+this.ColumnList(columns)+" FROM "+this.Relation(table.Schema,table.Name);
                if(query.SystemTimeAsOf is{} asOf){
                    if(!this.Server||!allowTemporalRestore){throw new NotSupportedException("FOR SYSTEM_TIME AS OF は SQL Server の OWNER 手続きでのみ復元できます。");}
                    sql+=" FOR SYSTEM_TIME AS OF "+this.Expression(asOf);
                }
            }else{
                throw new NotSupportedException("SQL の問い合わせ元を解決できません。");
            }
            var orders=new List<NativeOrdering>();
            var row=this.RowAlias("q");
            NativeGroup? grouping=null;
            var having="";
            for(var index=done;index<query.Stages.Length;index++){
                var stage=query.Stages[index];
                if(grouping is not null&&stage is not(NativeSelect or NativeFilter)){
                    throw new NotSupportedException("グループ化とその結果の射影の間に未対応の演算があります。");
                }
                switch(stage){
                    case NativeFilter filter when grouping is not null:
                        having+=(having.Length==0?" HAVING ":" AND ")+this.Expression(GroupProjection(filter.Predicate,grouping));
                        break;
                    case NativeFilter filter:sql="SELECT "+this.ColumnList(columns)+" FROM ("+sql+") AS "+row+" WHERE "+this.Expression(filter.Predicate);break;
                    case NativeSelect select:
                        if(orders.Any(o=>o.Expression is not NativeColumnExpression c||!select.Columns.Any(p=>p.Name==c.Name&&p.Expression==c))){throw new NotSupportedException("Projection removes an ordering key; order-preserving projection is not implemented.");}
                        sql="SELECT "+string.Join(",",select.Columns.Select(c=>this.Expression(GroupProjection(c.Expression,grouping))+" AS "+this.Quote(c.Name)))+" FROM ("+sql+") AS "+row;
                        if(grouping is not null){
                            var keys=string.Join(",",grouping.Keys.Select(key=>this.Expression(key)));
                            if(grouping.Rollup&&!this.Server){throw new NotSupportedException("ROLLUP の SQL Server 以外への変換は未対応です。");}
                            sql+=" GROUP BY "+(grouping.Rollup?"ROLLUP ("+keys+")":keys);
                            sql+=having;
                            having="";
                            grouping=null;
                        }
                        break;
                    case NativeGroup group:
                        if(orders.Count!=0){throw new NotSupportedException("順序付きのグループ化は書き出せません。");}
                        grouping=group;
                        break;
                    case NativeJoin join:
                        if(!this.Server||orders.Count!=0||join.Right.Stages.Any(static stage=>stage is NativeOrder)){
                            throw new NotSupportedException("順序付き結合は書き出せません。");
                        }
                        var rhs=this.Query(join.Right,out var rightColumns);
                        var leftColumns=columns;
                        var leftAlias=this.RowAlias("l");
                        var rightAlias=this.RowAlias("r");
                        var projection=leftColumns.Select(column=>leftAlias+"."+this.Quote(column)+" AS "+this.Quote("Item1."+column))
                            .Concat(rightColumns.Select(column=>rightAlias+"."+this.Quote(column)+" AS "+this.Quote("Item2."+column)));
                        var predicate=join.Keys.Select(key=>this.Expression(key.Left,leftAlias)+" = "+this.Expression(key.Right,rightAlias));
                        var conditions=predicate.ToList();
                        if(join.On is{} extra){
                            var enclosing=this.appliedColumns;
                            this.appliedColumns=leftColumns.Select(column=>KeyValuePair.Create("Item1."+column,leftAlias+"."+this.Quote(column)))
                                .Concat(rightColumns.Select(column=>KeyValuePair.Create("Item2."+column,rightAlias+"."+this.Quote(column)))).ToDictionary(StringComparer.Ordinal);
                            try{conditions.Add(this.Expression(extra));}finally{this.appliedColumns=enclosing;}
                        }
                        var joinType=conditions.Count==0?" CROSS JOIN ":join.IsLeft?" LEFT JOIN ":" INNER JOIN ";
                        var on=conditions.Count==0?"":" ON "+string.Join(" AND ",conditions);
                        sql="SELECT "+string.Join(",",projection)+" FROM ("+sql+") AS "+leftAlias+joinType+"("+rhs+") AS "+rightAlias+on;
                        columns=leftColumns.Select(static column=>"Item1."+column).Concat(rightColumns.Select(static column=>"Item2."+column)).ToArray();
                        break;
                    case NativeXmlApply:
                        if(!this.Server||orders.Count!=0){throw new NotSupportedException("この XML APPLY は SQL に復元できません。");}
                        (sql,columns)=this.XmlApply(sql,columns,query.Stages,ref index);
                        break;
                    case NativeSetOperation set:
                        if(!this.Server||orders.Count!=0||set.Right.Stages.Any(static stage=>stage is NativeOrder)){
                            throw new NotSupportedException("順序付きの集合演算は書き出せません。");
                        }
                        var right=this.Query(this.Server&&set.Operator!="Concat"&&set.Right.Stages.LastOrDefault() is NativeDistinct?set.Right with{Stages=set.Right.Stages[..^1]}:set.Right,out var rhsColumns);
                        if(!columns.SequenceEqual(rhsColumns,StringComparer.Ordinal)){
                            throw new NotSupportedException("集合演算の出力列が一致しません。");
                        }
                        var setOperator=set.Operator switch{
                            "Union"=>" UNION ","Concat"=>" UNION ALL ","Intersect"=>" INTERSECT ","Except"=>" EXCEPT ",
                            _=>throw new NotSupportedException("集合演算を解決できません。")
                        };
                        sql+=setOperator+right;
                        // 最後の演算なら、そのまま結果になる。
                        if(!this.Server||index<query.Stages.Length-1||query.VisibleResultColumns is not null){sql="SELECT "+this.ColumnList(columns)+" FROM ("+sql+") AS "+row;}
                        break;
                    case NativeOrder order:
                        if(!order.ThenBy){orders.Clear();}else if(orders.Count==0){throw new NotSupportedException("ThenBy requires an ordering.");}
                        orders.Add(order.Ordering);break;
                    case NativeTake take:
                        if(orders.Count==0){throw new NotSupportedException("Take requires an explicit ordering for reproducible SQL selection.");}
                        var selected=this.ColumnList(columns);
                        if(this.Server){sql="SELECT TOP ("+take.Count.ToString(CultureInfo.InvariantCulture)+") "+selected+" FROM ("+sql+") AS "+row+this.Order(orders);}
                        else{sql="SELECT "+selected+" FROM ("+sql+") AS "+row+this.Order(orders)+" LIMIT "+take.Count.ToString(CultureInfo.InvariantCulture);}
                        sql="SELECT "+selected+" FROM ("+sql+") AS limited";
                        break;
                    case NativeLimit limit:
                        if(!this.Server||orders.Count!=0){throw new NotSupportedException("先頭の行だけを取る指定は、この形では書き出せません。");}
                        sql="SELECT TOP ("+this.Expression(limit.Count)+") "+(limit.Percent?"PERCENT ":"")+this.ColumnList(columns)+" FROM ("+sql+") AS "+row+this.Order(limit.Order);
                        break;
                    case NativeDistinct:
                        if(orders.Count>0){throw new NotSupportedException("Distinct over an ordered sequence requires a stable-distinct implementation.");}
                        sql="SELECT DISTINCT "+this.ColumnList(columns)+" FROM ("+sql+") AS "+row;break;
                    case NativeAggregate aggregate:
                        var operand="*";if(aggregate.Expression is not null){operand=this.Expression(aggregate.Expression);}
                        var operation=aggregate.Operator.ToUpperInvariant();
                        if(operation is "COUNT" or "LONGCOUNT"){
                            if(aggregate.Expression is not null){throw new NotSupportedException("Count predicates require a preceding filter.");}
                            operation="COUNT";if(this.Server&&aggregate.Operator=="LongCount"){operation="COUNT_BIG";}
                        }else if(operation is "SQLAVG" or "SQLMIN" or "SQLMAX" or "SQLSUM"&&this.Server&&aggregate.Expression is not null){
                            operation=operation[3..];
                        }
                        else if(operation is not "SUM"){throw new NotSupportedException("The empty-sequence and numeric semantics for "+aggregate.Operator+" are not implemented.");}
                        var value=operation+"("+operand+")";
                        if(aggregate.Operator.Equals("Sum",StringComparison.OrdinalIgnoreCase)){value="COALESCE("+value+",0)";}
                        sql="SELECT "+value+" AS "+this.Quote("Value")+" FROM ("+sql+") AS "+row;orders.Clear();break;
                    default:throw new NotSupportedException("Unknown native query stage.");
                }
                if(stage is NativeSelect selectStage){columns=selectStage.Columns.Select(static column=>column.Name).ToArray();}
                if(stage is NativeAggregate){columns=["Value"];}
            }
            if(grouping is not null){throw new NotSupportedException("グループ化の結果の射影がありません。");}
            if(query.VisibleResultColumns is{} count&&count<columns.Length){
                columns=columns[..count];
                sql="SELECT "+this.ColumnList(columns)+" FROM ("+sql+") AS "+row;
            }
            return sql+this.Order(orders);
        }

        private string? Flat(NativeQuery query,out string[] columns){
            columns=[];
            var stages=query.Stages;
            if(!this.Server||query.SystemTimeAsOf is not null||query.RecursiveCte is not null||!query.RecursiveSourceColumns.IsDefault||query.VisibleResultColumns is not null
                ||stages.Any(static stage=>stage is NativeXmlApply)){return null;}
            var end=stages.Length;
            var distinct=end>0&&stages[end-1] is NativeDistinct;
            if(distinct){end--;}
            var select=end>0?stages[end-1] as NativeSelect:null;
            if(select is not null){end--;}
            // 集約は、先頭だけを取った後の行を数える。1つの SELECT に書くと、集約した後の行から先頭を取ってしまう。
            var aggregates=select is not null&&select.Columns.Any(static column=>PublishedSqlObjects.HasAggregate(column.Expression));
            var limit=end>0&&!distinct&&!aggregates?stages[end-1] as NativeLimit:null;
            if(limit is not null){end--;}
            var last=end;
            while(last>0&&stages[last-1] is NativeFilter){last--;}
            var group=select is not null&&limit is null&&last>0?stages[last-1] as NativeGroup:null;
            var having=group is null?[]:stages[last..end];
            if(group is not null){end=last-1;}
            var start=end;
            while(start>0&&stages[start-1] is NativeFilter or NativeJoin){start--;}
            var source=query with{Stages=stages[..start]};
            if(start==stages.Length||source.Stages.Any(static stage=>stage is NativeOrder)){return null;}
            var enclosing=this.appliedColumns;
            try{
                var row=this.RowAlias("q");
                var filters=new List<string>();
                string from;
                string[] names;
                var singleton=false;
                if(this.Joined(query with{Stages=stages[..end]},filters) is{} joined){(from,names)=(" FROM "+joined,[..this.appliedColumns!.Keys]);}
                else{
                    this.appliedColumns=null;
                    filters.Clear();
                    if(stages[start..end].Any(static stage=>stage is NativeJoin)){return null;}
                    singleton=source is{Singleton:not null,Stages.IsEmpty:true};
                    if(source is{Table:{} table,Stages.IsEmpty:true}){(from,names)=(" FROM "+this.Relation(table.Schema,table.Name),table.Columns.Select(static column=>column.Name).ToArray());}
                    else{from=" FROM ("+this.Query(source,out names)+")";}
                    filters.AddRange(stages[start..end].Cast<NativeFilter>().Select(filter=>this.Expression(filter.Predicate)));
                }
                var items=(select is null?names.Select(static name=>new NativeProjection(name,new NativeColumnExpression(name))):select.Columns)
                    .Select(column=>(column.Name,Value:column.Expression is NativeColumnExpression{OuterDepth:0},Text:this.Expression(GroupProjection(column.Expression,group)))).ToArray();
                // 同じ名前の列をそのまま返すときは、名前を付けない。
                var list=string.Join(",",items.Select(item=>item.Value&&(item.Text==this.Quote(item.Name)||item.Text.EndsWith("."+this.Quote(item.Name),StringComparison.Ordinal))
                    ?item.Text:item.Text+" AS "+this.Quote(item.Name)));
                var tail=filters.Count==0?"":" WHERE "+string.Join(" AND ",filters);
                if(group is not null){
                    var keys=string.Join(",",group.Keys.Select(key=>this.Expression(key)));
                    // まとめたキーが全部出ていれば、同じ行は2つ出ない。
                    if(!group.Rollup&&group.Keys.All(key=>this.Expression(key) is var text&&items.Any(item=>item.Text==text))){distinct=false;}
                    tail+=" GROUP BY "+(group.Rollup?"ROLLUP ("+keys+")":keys);
                    if(!having.IsEmpty){tail+=" HAVING "+string.Join(" AND ",having.Cast<NativeFilter>().Select(filter=>this.Expression(GroupProjection(filter.Predicate,group))));}
                }
                var top="";
                if(limit is not null){
                    top="TOP ("+this.Expression(limit.Count)+") "+(limit.Percent?"PERCENT ":"");
                    // 名前だけを書くと、同じ名前の結果の列の方で並ぶ。
                    if(!limit.Order.IsEmpty){tail+=" ORDER BY "+string.Join(",",limit.Order.Select(key=>this.Expression(key.Expression,this.appliedColumns is null?row:null)+(key.Descending?" DESC":"")));}
                }
                // 表を読まない SELECT は、値が仮の行を見ていなければ、FROM が要らない。
                if(singleton&&select is not null&&group is null&&!Regex.IsMatch(list+tail,@"(?<!AS )\[Value\]",RegexOptions.CultureInvariant)){from="";}
                // 表の別名は、副問い合わせや並べ替えが見るときと、入れ子の SELECT だけに要る。
                else if(this.appliedColumns is null&&(from.EndsWith(')')||(list+tail).Contains(row+".[",StringComparison.Ordinal))){from+=" AS "+row;}
                columns=items.Select(static item=>item.Name).ToArray();
                return "SELECT "+(distinct?"DISTINCT ":"")+top+list+from+tail;
            }finally{this.appliedColumns=enclosing;}
        }

        private static NativeExpression GroupProjection(NativeExpression expression,NativeGroup? group){
            if(group is not null){
                foreach(var key in group.Keys){
                    if(key is NativeSqlOperator{Operator:"GroupCollation",Operands:[var operand,_]}&&operand==expression){return key;}
                }
            }
            return expression;
        }

        private (string Sql,string[] Columns) XmlApply(string sql,string[] columns,ImmutableArray<NativeQueryStage> stages,ref int index){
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

        private string VendorType(string server,string mysql){if(this.Server){return server;}return mysql;}
        private string Order(IEnumerable<NativeOrdering>orders){
            var items=orders.Select(o=>{var direction=" ASC";if(o.Descending){direction=" DESC";}return this.Expression(o.Expression)+direction;}).ToArray();
            if(items.Length==0){return "";}return " ORDER BY "+string.Join(",",items);
        }

        public string Routine(NativeQueryDefinition definition,string sql){
            var name=this.Relation(definition.Schema,definition.Name);
            if(!definition.ProcedureStatements.IsDefault&&definition.ProcedureOptions==SqlServerProcedureOptions.None){
                if(!this.Server){throw new NotSupportedException("文を1つずつ実行する手続きは、まだ SQL Server の形でしか書けません。");}
                return this.StatementProcedure(definition);
            }
            if(!definition.ProcedureStatements.IsDefault){
                if(!this.Server||definition.Parameters is not [{IsOutput:true}]||definition.ProcedureOptions!=SqlServerProcedureOptions.NoCount){
                    throw new NotSupportedException("書き込み手続きの SQL 方言または設定を復元できません。");
                }
                return this.WriteProcedure(name,definition.Parameters[0],definition.ProcedureStatements);
            }
            if(definition.Query.RecursiveCte is{} recursive){
                if(!this.Server||!definition.IsProcedure||definition.SqlRowCount is not null||definition.ExecuteAsOwner
                    ||definition.Assignment is not null||definition.EmptyResultCheck is not null){
                    throw new NotSupportedException("この再帰 CTE 手続きの SQL 方言または実行設定を復元できません。");
                }
                var parameters=string.Join(",",definition.Parameters.Select(this.ProcedureParameter));
                var noCount=definition.ProcedureOptions.HasFlag(SqlServerProcedureOptions.NoCount)?"SET NOCOUNT ON; ":"";
                var anchor=this.RecursiveMember(recursive.Anchor,recursive.Columns,expectSelfReference:false);
                var step=this.RecursiveMember(recursive.Step,recursive.Columns,expectSelfReference:true);
                return "CREATE PROCEDURE "+name+(parameters.Length==0?"":" "+parameters)+" AS BEGIN "+noCount+";WITH "+RecursiveCteName
                    +" ("+this.ColumnList(recursive.Columns)+") AS ("+anchor+" UNION ALL "+step+") "+sql
                    +" OPTION (MAXRECURSION "+recursive.MaxRecursion.ToString(CultureInfo.InvariantCulture)+"); END;";
            }
            if(!definition.ProcedurePrints.IsDefault){
                if(!this.Server){throw new NotSupportedException("PRINT 手続きは SQL Server でのみ復元できます。");}
                var noCount=definition.ProcedureOptions.HasFlag(SqlServerProcedureOptions.NoCount)?"SET NOCOUNT ON; ":"";
                var prints=string.Concat(definition.ProcedurePrints.Select(value=>"PRINT "+this.Expression(value)+"; "));
                return "CREATE PROCEDURE "+name+" AS BEGIN "+noCount+prints+"RETURN 0; END;";
            }
            if(definition.IsInlineTableFunction){
                if(!this.Server||definition.IsNativeTableFunction&&!definition.IsSchemaBound||definition.Query.Stages.Any(static stage=>stage is NativeOrder)){
                    throw new NotSupportedException("インラインテーブル値関数の SQL 方言または行順序を復元できません。");
                }
                var arguments=string.Join(",",definition.Parameters.Select(this.ProcedureParameter));
                var binding=definition.IsNativeTableFunction?" WITH SCHEMABINDING, NATIVE_COMPILATION":definition.IsSchemaBound?" WITH SCHEMABINDING":"";
                return $"CREATE FUNCTION {name} ({arguments}) RETURNS TABLE{binding} AS RETURN ({sql});";
            }
            if(definition.IsView){
                if(definition.Query.Stages.Any(static stage=>stage is NativeOrder)){
                    throw new NotSupportedException("ビューの行順序を保証できません。");
                }
                return "CREATE VIEW "+name+" AS "+sql+";";
            }
            if(this.Server){
                var parameters=string.Join(",",definition.Parameters.Select(ProcedureParameter));
                if(parameters.Length>0){name+=" "+parameters;}
                var settings=definition.SqlRowCount is{} count?"SET ROWCOUNT "+count.ToString(CultureInfo.InvariantCulture)+"; ":"";
                var noCount=!definition.IsProcedure||definition.ProcedureOptions.HasFlag(SqlServerProcedureOptions.NoCount)?"SET NOCOUNT ON; ":"";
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
            if(definition.EmptyResultCheck is not null){throw new NotSupportedException("0行時の通知と THROW は SQL Server でのみ復元できます。");}
            var inputs=string.Join(",",definition.Parameters.Select(p=>"IN "+this.Quote("p_"+p.Name)+" "+this.Type(p.ClrType)));
            sql=new Dialect(vendor,true).Query(definition.Query);
            return "CREATE PROCEDURE "+name+"("+inputs+") READS SQL DATA BEGIN "+sql+"; END";
        }

        private string RecursiveMember(NativeQuery query,ImmutableArray<string> expectedColumns,bool expectSelfReference){
            if(query.Stages.LastOrDefault() is not NativeSelect projection
                ||!projection.Columns.Select(static column=>column.Name).SequenceEqual(expectedColumns,StringComparer.Ordinal)
                ||References(query,omitProjection:true)!=(expectSelfReference?1:0)){
                throw new NotSupportedException("再帰 CTE の射影列または自己参照を復元できません。");
            }
            return this.Query(query);

            static int References(NativeQuery query,bool omitProjection=false){
                var references=query.RecursiveSourceColumns.IsDefault?0:1;
                foreach(var stage in query.Stages.Take(query.Stages.Length-(omitProjection?1:0))){
                    switch(stage){
                        case NativeFilter:break;
                        case NativeJoin{IsLeft:false} join:references+=References(join.Right);break;
                        default:throw new NotSupportedException("再帰 CTE の初期項または再帰項に未対応の演算があります。");
                    }
                }
                return references;
            }
        }
        private string ProcedureParameter(NativeParameter parameter){
            var name="@"+parameter.Name;
            if(!Regex.IsMatch(name,@"\A@[\p{L}_][\p{L}\p{Nd}_]*\z",RegexOptions.CultureInvariant)
                ||parameter.SqlServerName is{} original&&!string.Equals(name,original,StringComparison.Ordinal)){
                throw new NotSupportedException("SQL Server に対応する引数名がありません。 "+parameter.Name);
            }
            var type=parameter.SqlServerType??SqlRoutineSignatures.ScalarSqlType(parameter.ClrType)??this.Type(parameter.ClrType);
            if(parameter.SqlServerType is not null&&!CompatibleType(parameter.ClrType,type)&&!ConversionType.IsMatch(type)){
                throw new NotSupportedException($"引数 {name} の C# の型と SQL Server の型 {type} を照合できません。");
            }
            var defaultValue=parameter.DefaultValue is{} value?" = "+(value.Value switch{
                // 引数の既定値には計算式を書けない。
                double number when this.Server=>RealDefault(number.ToString("R",CultureInfo.InvariantCulture)),
                float number when this.Server=>RealDefault(number.ToString("R",CultureInfo.InvariantCulture)),
                byte[] bytes when this.Server=>"0x"+Convert.ToHexString(bytes),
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

        public string Scalar(NativeScalarFunction function){
            if(!this.Server||!CompatibleType(function.ReturnClrType,function.ReturnSqlType)){
                throw new NotSupportedException($"戻り値の C# の型と SQL Server の型 {function.ReturnSqlType} を照合できません。");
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
            return $"CREATE FUNCTION {this.Relation(function.Schema,function.Name)} ({string.Join(",",function.Parameters.Select(this.ProcedureParameter))}) "
                +$"RETURNS {function.ReturnSqlType}{execution} AS BEGIN {string.Concat(function.Statements.Select(this.ScalarStatement))}RETURN {this.Expression(function.Result)}; END;";
        }

        internal string TableFunction(NativeQueryDefinition definition,NativeTableFunction function){
            if(!this.Server||function.Columns.IsEmpty||function.Columns.Any(static column=>!CompatibleType(column.ClrType,column.SqlType))){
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

        private string Expression(NativeExpression expression,string? qualifier=null){
            switch(expression){
                case NativeColumnExpression column:
                    if(column.OuterDepth==0&&qualifier is null&&this.appliedColumns?.TryGetValue(column.Name,out var applied)==true){return applied;}
                    if(column.OuterDepth!=0){
                        if(column.OuterDepth<1||column.OuterDepth>this.outerRows.Count){
                            throw new NotSupportedException("相関副問い合わせの外側の行を SQL で参照できません。");
                        }
                        if(this.outerColumns[^column.OuterDepth]?.TryGetValue(column.Name,out var outer)==true){return outer;}
                        qualifier=this.outerRows[^column.OuterDepth];
                    }
                    return (qualifier is null?"":qualifier+".")+this.Quote(column.Name);
                case NativeParameterExpression parameter:
                    if(routineParameters&&!this.Server){return this.Quote("p_"+parameter.Name);}return "@"+parameter.Name;
                case NativeConstantExpression constant:return this.Literal(constant.Value);
                case NativeUnaryExpression unary:
                    var operation=unary.Operator;if(operation=="!"){operation="NOT ";}
                    var unaryText=this.Expression(unary.Operand,qualifier);
                    // -- は注釈になるので、負の数の前には空白を置く。
                    return "("+operation+(operation=="-"&&unaryText.StartsWith('-')?" ":"")+unaryText+")";
                case NativeBinaryExpression binary:return this.Binary(binary,qualifier);
                case NativeGroupedAggregate grouped:
                    var function=grouped.Function is "COUNT" or "COUNT_BIG" or "SUM" or "AVG" or "MIN" or "MAX"?grouped.Function
                        :throw new NotSupportedException("集約関数を解決できません。");
                    var operand=grouped.Operand is{} value?this.Expression(value,qualifier):"*";
                    return function+"("+(grouped.IsDistinct?"DISTINCT ":"")+operand+")";
                case NativeSqlConversion conversion:
                    if(!this.Server||!ConversionType.IsMatch(conversion.Type)){
                        throw new NotSupportedException("SQL の型変換を復元できません。");
                    }
                    var style=conversion.Style is{} number?","+number.ToString(CultureInfo.InvariantCulture):"";
                    return "CONVERT("+conversion.Type+","+this.Expression(conversion.Operand,qualifier)+style+")";
                case NativeSqlOperator sqlOperator:
                    if(!this.Server){throw new NotSupportedException("SQL Server 組み込み関数を他の SQL へ変換できません。");}
                    return this.SqlOperator(sqlOperator,qualifier);
                case NativeScalarQuery scalar:
                    this.outerRows.Add(qualifier??this.RowAlias("q"));
                    var enclosing=this.appliedColumns;
                    this.outerColumns.Add(enclosing);
                    this.appliedColumns=null;
                    try{return "("+this.Query(scalar.Query)+")";}finally{
                        this.appliedColumns=enclosing;
                        this.outerColumns.RemoveAt(this.outerColumns.Count-1);
                        this.outerRows.RemoveAt(this.outerRows.Count-1);
                    }
                case NativeScalarCall call when this.Server:
                    return this.Relation(call.Schema,call.Name)+"("+string.Join(",",call.Arguments.Select(argument=>this.Expression(argument,qualifier)))+")";
                default:throw new NotSupportedException("Unknown native expression.");
            }
        }

        // SQL Server は -2*a を -(2*a) と読むので、途中の値が型の範囲を超えることがある。
        private static string Signed(string value)=>value.StartsWith('-')?"("+value+")":value;

        private string SqlOperator(NativeSqlOperator expression,string? qualifier){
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
                case "Len" when this.Server&&args.Length==1:return "LEN("+args[0]+")";
                case "ConcatStrings" when this.Server&&args.Length is >=2 and <=254:return "CONCAT("+string.Join(",",args)+")";
                case "Replicate" when args.Length==2:return "REPLICATE("+string.Join(",",args)+")";
                case "LTrim" or "RTrim" when args.Length==1:return expression.Operator.ToUpperInvariant()+"("+args[0]+")";
                case "Replace" when args.Length==3:return "REPLACE("+string.Join(",",args)+")";
                case "Collate" when this.Server&&expression.Operands is [_,NativeConstantExpression{Value:string name}]
                    &&Regex.IsMatch(name,@"\A[A-Za-z0-9_]+\z",RegexOptions.CultureInvariant):
                    return "("+args[0]+" COLLATE "+name+")";
                case "GroupCollation" when expression.Operands is [NativeColumnExpression,NativeConstantExpression{Value:string groupCollation}]
                    &&Regex.IsMatch(groupCollation,@"\A[A-Za-z0-9_]+\z",RegexOptions.CultureInvariant):
                    return "("+args[0]+" COLLATE "+groupCollation+")";
                case "DataLength" when args.Length==1:return "DATALENGTH("+args[0]+")";
                case "HierarchyAncestor" when this.Server&&expression.Operands is [NativeColumnExpression,_]:
                    return args[0]+".GetAncestor("+args[1]+")";
                case "HierarchyPath" when this.Server&&expression.Operands is [NativeColumnExpression]:
                    return args[0]+".ToString()";
                case "XmlValue" when expression.Operands is [NativeColumnExpression,NativeConstantExpression{Value:string},NativeConstantExpression{Value:string xmlType}]
                    &&(xmlType is "int" or "money" or "bit"||CompatibleDecimal(xmlType)||Regex.IsMatch(xmlType,@"\Anvarchar\((max|[1-9][0-9]{0,3})\)\z",RegexOptions.CultureInvariant)):
                    return args[0]+".value("+args[1]+","+args[2]+")";
                case "XmlExist" or "XmlQuery" when this.Server&&expression.Operands is [NativeColumnExpression,NativeConstantExpression{Value:string}]:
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
                case "IsNullValue" when this.Server&&args.Length==2:return "ISNULL("+string.Join(",",args)+")";
                case "Grouping" when args.Length==1:return "GROUPING("+args[0]+")";
                case "Like" or "AnsiLike" when expression.Operands is [_,_,NativeConstantExpression{Value:null or string} likeRule,NativeConstantExpression escape]
                    &&(likeRule.Value is null||Regex.IsMatch((string)likeRule.Value,@"\A[A-Za-z0-9_]+\z",RegexOptions.CultureInvariant))&&escape.Value is null or char:
                    // nvarchar の LIKE は、値の後ろの空白も照合する。varchar の LIKE は、余った空白を無視する。
                    var likePattern=expression.Operator=="Like"||!this.Server?args[1]
                        :expression.Operands[1] is NativeConstantExpression{Value:string plainPattern}&&plainPattern.All(char.IsAscii)?args[1].TrimStart('N'):"CONVERT(varchar(max),"+args[1]+")";
                    var likeEscape=escape.Value is char escapeCharacter?" ESCAPE "+(expression.Operator=="Like"||!this.Server?args[3]:args[3].TrimStart('N')):"";
                    var likeCollation=likeRule.Value is null?"":" COLLATE "+likeRule.Value;
                    return "("+args[0]+likeCollation+" LIKE "+likePattern+likeCollation+likeEscape+")";
                // 長さがちょうど合う ASCII の定数は、そのまま varchar の定数で書ける。
                case "NonNullLiteral" when this.Server&&expression.Operands is [NativeSqlConversion{Style:null,Type:var sized,Operand:NativeConstantExpression{Value:string literal}},_]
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
                case "IsMember" when this.Server&&args.Length==1:return "IS_MEMBER("+args[0]+")";
                case "SessionContext" when args.Length==1:return "SESSION_CONTEXT("+args[0]+")";
                case "UserName" when args.Length==0:return "USER_NAME()";
                case "CurrentUser" when this.Server&&args.Length==0:return "CURRENT_USER";
                case "TransactionState" when this.Server&&args.Length==0:return "XACT_STATE()";
                case "LastIdentity" when this.Server&&args.Length==0:return "@@IDENTITY";
                case "ErrorNumber" or "ErrorSeverity" or "ErrorState" or "ErrorProcedure" or "ErrorLine" or "ErrorMessage"
                    when this.Server&&args.Length==0:
                    return "ERROR_"+expression.Operator[5..].ToUpperInvariant()+"()";
                case "OriginalLogin" when args.Length==0:return "ORIGINAL_LOGIN()";
                case "DateDiffYear" when args.Length==2:return "DATEDIFF(year,"+string.Join(",",args)+")";
                case "DateAddMillisecond" when args.Length==2:return "DATEADD(millisecond,"+string.Join(",",args)+")";
                case "DateAddMonth" when args.Length==2:return "DATEADD(month,"+string.Join(",",args)+")";
                default:return this.StatementOperator(expression,args);
            }
        }

        private string Binary(NativeBinaryExpression binary,string? qualifier){
            var left=this.Expression(binary.Left,qualifier);var right=this.Expression(binary.Right,qualifier);
            if(binary.SqlCollation is{} collation){
                if(!this.Server||!Regex.IsMatch(collation,@"\A[A-Za-z0-9_]+\z",RegexOptions.CultureInvariant)){
                    throw new NotSupportedException("文字列比較の SQL Server 照合順序を復元できません。");
                }
                left+=" COLLATE "+collation;
                right+=" COLLATE "+collation;
            }
            if(binary.Text is{} rule){
                if(!this.Server){throw new NotSupportedException("文字列比較の SQL Server 照合順序を復元できません。");}
                if(!rule.IgnoresTrailingSpaces){throw new NotSupportedException("SQL Server の文字の比較は、後ろの空白の違いを無視します。比べる値の両方に TrimEnd(' ') を付けてください。");}
                if(rule.Collation is{} name){
                    if(!Regex.IsMatch(name,@"\A[A-Za-z0-9_]+\z",RegexOptions.CultureInvariant)){throw new NotSupportedException("文字列比較の SQL Server 照合順序を復元できません。");}
                    left+=" COLLATE "+name;
                }
            }
            if(!binary.UsesSqlNullSemantics&&(binary.Left is NativeConstantExpression{Value:null}||binary.Right is NativeConstantExpression{Value:null})){
                var operand=left;if(binary.Left is NativeConstantExpression{Value:null}){operand=right;}
                if(binary.Operator=="=="){return "("+operand+" IS NULL)";}if(binary.Operator=="!="){return "("+operand+" IS NOT NULL)";}
            }
            if(binary.OrdinalText){
                string same;
                if(this.Server){same="("+left+" COLLATE Latin1_General_100_BIN2 = "+right+" COLLATE Latin1_General_100_BIN2 AND DATALENGTH("+left+")=DATALENGTH("+right+"))";}
                else{same="(CAST("+left+" AS BINARY)=CAST("+right+" AS BINARY))";}
                var equal="(("+left+" IS NULL AND "+right+" IS NULL) OR ("+left+" IS NOT NULL AND "+right+" IS NOT NULL AND "+same+"))";
                if(binary.Operator=="!="){return "(NOT "+equal+")";}return equal;
            }
            if(binary.Operator is "+" or "-" or "*" or "/"){throw new NotSupportedException("Native arithmetic overflow and division semantics require a backend implementation.");}
            var operation=binary.Operator switch{"=="=>"=","!="=>"<>","&&"=>"AND","||"=>"OR",_=>binary.Operator};
            return "("+left+" "+operation+" "+right+")";
        }

        public string Literal(object?value){
            if(value is null){return "NULL";}
            if(value is string text){
                if(this.Server){return "N'"+text.Replace("'","''",StringComparison.Ordinal)+"'";}
                var bytes=new UTF8Encoding(false,true).GetBytes(text);return "CONVERT(X'"+Convert.ToHexString(bytes)+"' USING utf8mb4)";
            }
            if(value is bool boolean){if(boolean){return "1";}return "0";}
            if(value is char character){return this.Literal(character.ToString());}
            if(value is byte or sbyte or short or ushort or int or uint or long or ulong){return Convert.ToString(value,CultureInfo.InvariantCulture)!;}
            if(this.Server&&value is decimal decimalValue){return decimalValue.ToString(CultureInfo.InvariantCulture);}
            if(this.Server&&value is float single&&float.IsFinite(single)){return "CONVERT(real,'"+single.ToString("R",CultureInfo.InvariantCulture)+"')";}
            if(this.Server&&value is double @double&&double.IsFinite(@double)){var digits=@double.ToString("R",CultureInfo.InvariantCulture);return digits.Contains('E',StringComparison.Ordinal)?digits:digits+"E0";}
            throw new NotSupportedException("Exact SQL literal conversion is not implemented for "+value.GetType());
        }
    }
}
