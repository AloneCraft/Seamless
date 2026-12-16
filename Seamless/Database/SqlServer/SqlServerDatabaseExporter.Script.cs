using Microsoft.SqlServer.TransactSql.ScriptDom;
using System.Collections;
using System.Globalization;
using System.Text;
using Seamless.Database.Transfer;

namespace Seamless.Database.SqlServer;

public static partial class SqlServerDatabaseExporter{
    /// <summary>公開した C# の定義と確定済みの行を、SQL Server の空の DB に適用する単一ファイルへ書き出す。</summary>
    public static async Task WriteRestoreScriptAsync(DatabaseContainer database,SeamlessCatalog catalog,string destination,CancellationToken cancellationToken=default){
        ArgumentNullException.ThrowIfNull(database);
        await WriteRestoreScriptAsync(database,catalog,destination,new("",database.DatabaseName),cancellationToken).ConfigureAwait(false);
    }

    internal static async Task WriteRestoreScriptAsync(DatabaseContainer database,SeamlessCatalog catalog,string destination,SqlServerExportOptions options,CancellationToken cancellationToken,
        IProgress<GeneratedTableLoadProgress>? progress=null,Action? finalizing=null){
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        var plan=Prepare(catalog,options,database.GetType(),cancellationToken);
        var ordered=OrderExportObjects(plan,cancellationToken);
        if(plan.Target.ImportedSqlColumnEncryption is not null||plan.Target.ImportedSqlMemoryOptions is not null){
            throw new InvalidDataException("暗号化列またはメモリ最適化ファイルグループを含む DB は単一ファイルで書き出せません。");
        }
        var staged=destination+"."+Guid.NewGuid().ToString("N")+".pending";
        var owned=false;
        try{
            await using(var stream=new FileStream(staged,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,FileOptions.Asynchronous)){
                owned=true;
                await using var writer=new StreamWriter(stream,new UTF8Encoding(false,true),65536);
                var script=plan.Script;
                foreach(var statement in new[]{SqlServerSchemaScript.IndexSessionOptions}.Concat(script.Schemas).Concat(script.AliasTypes)
                    .Concat(script.XmlSchemaCollections).Concat(script.TableTypes).Concat(script.Sequences)
                    .Concat(ordered.Where(static item=>item.BeforeData).SelectMany(static item=>item.Statements()))){
                    await Batch(statement).ConfigureAwait(false);
                }
                if(!options.SchemaOnly){
                    var begin=database.GetType().GetMethod("BeginRead",[typeof(CancellationToken)])
                        ??throw new InvalidOperationException("DB に読み取りの入口(BeginRead)がありません。");
                    using(global::Seamless.Collections.Tsavorite.Scans.Lookup.RequestSequential())
                    using(var read=(IDisposable)begin.Invoke(database,[cancellationToken])!){
                        foreach(var table in plan.Tables){
                            var relation=SqlServerSchemaScript.Quote(table.Schema)+"."+SqlServerSchemaScript.Quote(table.Name);
                            var tableDefinition=plan.Target.Schemas.Single(schema=>schema.Name==table.Schema).Tables.Single(item=>item.Name==table.Name);
                            var definitions=tableDefinition.Columns.ToDictionary(static column=>column.Name,StringComparer.Ordinal);
                            var insertColumns=table.Columns.Where(column=>definitions[column.Name] is{ComputedDefinition:null} item
                                &&item.Type.SqlTypeName is not ("rowversion" or "timestamp")).ToArray();
                            var identity=insertColumns.Any(column=>definitions[column.Name].IsIdentity);
                            if(identity){await Batch("SET IDENTITY_INSERT "+relation+" ON;").ConfigureAwait(false);}
                            using var rows=new RowReader((IEnumerable)Path(read,table.ObjectName),insertColumns,progress,relation);
                            if(insertColumns.Length==0){
                                while(rows.Read()){await Batch("INSERT INTO "+relation+" DEFAULT VALUES;").ConfigureAwait(false);}
                            }else{
                                var names=string.Join(",",insertColumns.Select(column=>SqlServerSchemaScript.Quote(column.Name)));
                                var header="INSERT INTO "+relation+" ("+names+") VALUES\n";
                                var statement=new StringBuilder(header);
                                var values=new string[insertColumns.Length];
                                var rowCount=0;
                                while(rows.Read()){
                                    cancellationToken.ThrowIfCancellationRequested();
                                    long rowLength=values.Length+1L; // 両端の括弧と列間のコンマ
                                    for(var index=0;index<values.Length;index++){
                                        values[index]=ScriptValue(rows.GetValue(index));
                                        rowLength+=values[index].Length;
                                    }
                                    // SQL Server の VALUES 上限より小さくし、LOB を含むバッチのサイズも抑える。
                                    if(rowCount>0&&(rowCount==256||statement.Length+rowLength>1_000_000)){
                                        await Batch(statement.Append(';').ToString()).ConfigureAwait(false);
                                        statement.Clear().Append(header);
                                        rowCount=0;
                                    }
                                    if(rowCount>0){statement.Append(",\n");}
                                    statement.Append('(').AppendJoin(',',values).Append(')');
                                    rowCount++;
                                }
                                if(rowCount>0){await Batch(statement.Append(';').ToString()).ConfigureAwait(false);}
                            }
                            if(identity){await Batch("SET IDENTITY_INSERT "+relation+" OFF;").ConfigureAwait(false);}
                            progress?.Report(new(relation,rows.Count,true));
                        }
                    }
                }
                finalizing?.Invoke();
                foreach(var statement in script.Constraints.Concat(script.TemporalStatements).Concat(script.FullTextStatements)
                    .Concat(ordered.Where(static item=>!item.BeforeData).SelectMany(static item=>item.Statements()))
                    .Concat(script.Triggers).Concat(script.SequenceStates)
                    .Concat(script.DatabaseTriggers).Concat(ExportAccessStatements(plan.Target,plan.Objects))){
                    await Batch(statement).ConfigureAwait(false);
                }
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);

                async Task Batch(string sql){
                    cancellationToken.ThrowIfCancellationRequested();
                    await writer.WriteLineAsync(sql.AsMemory(),cancellationToken).ConfigureAwait(false);
                    await writer.WriteLineAsync("GO".AsMemory(),cancellationToken).ConfigureAwait(false);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(staged,destination);
            owned=false;
        }finally{
            if(owned){File.Delete(staged);}
        }
    }

    private static string ScriptValue(object value)=>value switch{
        DBNull=>"NULL",
        // ファイル実行時に改行コードが変わっても、元の UTF-16 コード単位を保存する。
        string text=>"CONVERT(nvarchar(max),0x"+Convert.ToHexString(global::System.Runtime.InteropServices.MemoryMarshal.AsBytes(text.AsSpan()))+")",
        byte[] bytes=>"0x"+Convert.ToHexString(bytes),
        bool bit=>bit?"1":"0",
        TimeSpan time when time>=TimeSpan.Zero&&time<TimeSpan.FromDays(1)=>"CONVERT(time(7),'"+time.ToString(@"hh\:mm\:ss\.fffffff",CultureInfo.InvariantCulture)+"')",
        DateTimeOffset moment=>"CONVERT(datetimeoffset(7),'"+moment.ToString("O",CultureInfo.InvariantCulture)+"')",
        DateTime date=>"CONVERT(datetime2(7), '"+date.ToString("yyyy-MM-ddTHH:mm:ss.fffffff",CultureInfo.InvariantCulture)+"',126)",
        Guid guid=>"'"+guid.ToString("D")+"'",
        float number when float.IsFinite(number)=>"CONVERT(real,'"+number.ToString("R",CultureInfo.InvariantCulture)+"')",
        double number when double.IsFinite(number)=>"CONVERT(float,'"+number.ToString("R",CultureInfo.InvariantCulture)+"')",
        byte or short or int or long or decimal=>Convert.ToString(value,CultureInfo.InvariantCulture)!,
        _=>throw new InvalidDataException("単一ファイルでは書き出せない列値の型です。 "+value.GetType().FullName)
    };
    internal static IReadOnlyList<SchemaScriptObject> OrderExportObjects(ExportPlan plan,CancellationToken cancellationToken){
        var objects=plan.Objects.Select(static item=>new SchemaScriptObject(
            item.Definition.Schema,item.Definition.Name,item.Definition.Definition,item.Kind==Rdbms.CompatibilityObjectKind.ScalarFunction,item.Definition.OwnershipStatement)).ToList();
        var tableIndex=0;
        foreach(var schema in plan.Target.Schemas){
            foreach(var table in schema.Tables){
                objects.Add(new(schema.Name,table.Name,plan.Script.Tables[tableIndex++],true));
            }
        }
        return OrderSchemaObjects(objects,cancellationToken);
    }

    internal sealed record SchemaScriptObject(string Schema,string Name,string Sql,bool BeforeData,string? OwnershipStatement=null){
        internal IEnumerable<string> Statements(){
            yield return this.Sql;
            if(this.OwnershipStatement is{} owner){yield return owner;}
        }
    }

    internal static IReadOnlyList<SchemaScriptObject> OrderSchemaObjects(IReadOnlyList<SchemaScriptObject> objects,CancellationToken cancellation,Action<long>? reserve=null){
        var positions=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        for(var index=0;index<objects.Count;index++){positions.Add(Key(objects[index].Schema,objects[index].Name),index);}
        var dependencies=new HashSet<int>[objects.Count];
        var dependents=new List<int>[objects.Count];
        var beforeData=new bool[objects.Count];
        for(var index=0;index<objects.Count;index++){dependents[index]=[];}
        var ready=new PriorityQueue<int,int>();
        var early=new Stack<int>();
        var parser=new TSql170Parser(true);
        for(var index=0;index<objects.Count;index++){
            cancellation.ThrowIfCancellationRequested();
            var item=objects[index];
            var fragment=parser.Parse(new StringReader(item.Sql),out var errors);
            if(errors.Count!=0){throw new InvalidDataException("Cannot order the SQL definition of "+item.Schema+"."+item.Name+".");}
            var references=new RestoreReferences();
            fragment.Accept(references);
            if(references.HasDatabaseQualifier){throw new InvalidDataException("The definition of "+item.Schema+"."+item.Name+" contains a database-qualified reference.");}
            var required=new HashSet<int>();
            foreach(var (schema,name,relation) in references.Names){
                if(schema is null&&relation&&references.CommonTables.Contains(name)){continue;}
                if(positions.TryGetValue(Key(schema??item.Schema,name),out var position)
                    ||schema is null&&positions.TryGetValue(Key("dbo",name),out position)){
                    if(position==index||!required.Add(position)){continue;}
                    reserve?.Invoke(64);
                    dependents[position].Add(index);
                }
            }
            dependencies[index]=required;
            if(required.Count==0){ready.Enqueue(index,index);}
            if(item.BeforeData){early.Push(index);}
        }
        while(early.TryPop(out var index)){
            cancellation.ThrowIfCancellationRequested();
            if(beforeData[index]){continue;}
            beforeData[index]=true;
            foreach(var dependency in dependencies[index]){early.Push(dependency);}
        }
        var ordered=new List<SchemaScriptObject>();
        while(ready.TryDequeue(out var index,out _)){
            cancellation.ThrowIfCancellationRequested();
            ordered.Add(objects[index] with{BeforeData=beforeData[index]});
            foreach(var dependent in dependents[index]){
                dependencies[dependent].Remove(index);
                if(dependencies[dependent].Count==0){ready.Enqueue(dependent,dependent);}
            }
        }
        if(ordered.Count!=objects.Count){throw new InvalidDataException("The SQL definitions have circular dependencies and cannot be ordered for restore.");}
        return ordered;
        static string Key(string schema,string name)=>schema+"\0"+name;
    }

    private sealed class RestoreReferences:TSqlFragmentVisitor{
        internal List<(string? Schema,string Name,bool Relation)> Names{get;}=[];
        internal HashSet<string> CommonTables{get;}=new(StringComparer.OrdinalIgnoreCase);
        internal bool HasDatabaseQualifier{get;private set;}
        public override void ExplicitVisit(CommonTableExpression node){
            this.CommonTables.Add(node.ExpressionName.Value);
            base.ExplicitVisit(node);
        }
        public override void ExplicitVisit(NamedTableReference node){this.Add(node.SchemaObject);base.ExplicitVisit(node);}
        public override void ExplicitVisit(SchemaObjectFunctionTableReference node){
            if(!node.SchemaObject.BaseIdentifier.Value.Equals("nodes",StringComparison.OrdinalIgnoreCase)){this.Add(node.SchemaObject);}
            base.ExplicitVisit(node);
        }
        public override void ExplicitVisit(FunctionCall node){
            if(node.CallTarget is MultiPartIdentifierCallTarget call&&node.FunctionName.Value.ToUpperInvariant() is not("VALUE" or "QUERY" or "EXIST" or "MODIFY")){
                if(call.MultiPartIdentifier.Identifiers.Count!=1){this.HasDatabaseQualifier=true;}
                else{this.Names.Add((call.MultiPartIdentifier.Identifiers[0].Value,node.FunctionName.Value,false));}
            }
            base.ExplicitVisit(node);
        }
        private void Add(SchemaObjectName name){
            if(name.DatabaseIdentifier is not null||name.ServerIdentifier is not null){this.HasDatabaseQualifier=true;}
            this.Names.Add((name.SchemaIdentifier?.Value,name.BaseIdentifier.Value,true));
        }
    }
}
