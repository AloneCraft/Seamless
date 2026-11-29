using System.Collections;
using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Query;
using Seamless.Execution;
using static Seamless.Database.SqlServer.SqlServerTriggerProgram;

namespace Seamless.Database.SqlServer;

internal sealed partial class SqlServerAfterTriggerTables{
    private sealed class WriteContext(SqlServerAfterTriggerTables tables,int count,TriggerActionType operation,
        IReadOnlySet<string>? setColumns,Action rollback,ExecutionScope resources,ExecutionOptions options,
        Action<Mutation,IEnumerable<(object?[] Key,object?[] Values)>> apply,Action<SqlServerTriggerProgram.Relation,Exception> reportError)
        :SqlServerTriggerExecutionContext(count,operation,setColumns,rollback){
        private static readonly IEqualityComparer<object?[]> keyComparer=EqualityComparer<object?[]>.Create(
            StructuralComparisons.StructuralEqualityComparer.Equals,StructuralComparisons.StructuralEqualityComparer.GetHashCode);
        private readonly SqlQueryEngine query=new(tables);

        public override void ReportError(string schema,string procedure,Exception error)=>reportError(new(procedure,schema,null),error);

        public override DateTime? ReadDate(string schema,string routine)=>(DateTime?)this.query.Prepare(
            "SELECT "+Quote(schema)+"."+Quote(routine)+"()",tables.DatabaseName).Execute(options:options).Rows.Single()[0];

        public override void InsertSelect(Relation table,string[] columns,string[] values,string from,string? where)=>
            this.InsertSelect(table,columns,values,from,where,[]);

        public override void InsertSelect(Relation table,string[] columns,string[] values,string from,string? where,
            params (string Name,string SqlType,object? Value)[] variables){
            var sql=SqlServerTriggerQueryParts.Select(values,from,where);
            var mutation=new Mutation(Target(table),[],columns.Select(static column=>new MutationColumn(column)).ToArray(),sql);
            var parameters=variables.Select(static variable=>new SqlParameter(variable.Name,SqlServerTriggerQueryParts.VariableType(variable.SqlType))).ToArray();
            var arguments=variables.ToDictionary(static variable=>variable.Name,static variable=>variable.Value,StringComparer.OrdinalIgnoreCase);
            apply(mutation,mutation.Evaluate(resources,this.query.Prepare(sql,tables.DatabaseName,parameters),arguments,options));
        }

        public override void UpdateSelect(Relation table,Assignment[] assignments,string? from,string where,params (string Name,DateTime? Value)[] dates){
            var target=Target(table);
            var keys=tables.Keys(target).ToArray();
            if(keys.Length==0){throw new SqlQueryException("A trigger update requires a primary key.",40515);}
            var source=SqlServerTriggerQueryParts.Table(table);
            var columns=keys.Select(key=>source+"."+Quote(key)).ToList();
            var mutations=new List<MutationColumn>();
            foreach(var assignment in assignments){
                if(!assignment.Xml){
                    columns.Add(assignment.Expression);
                    mutations.Add(new(assignment.Column));
                    continue;
                }
                var adjustment=XmlAdjustment.Read(assignment.Expression)??throw new SqlQueryException("Unsupported trigger XML update.",40515);
                columns.Add(source+"."+Quote(assignment.Column));
                columns.Add(adjustment.Input is{} input?Sql(input):"NULL");
                mutations.Add(new(assignment.Column,adjustment));
            }
            if(from is not null){source+=" CROSS JOIN "+from;}
            var sql=SqlServerTriggerQueryParts.Select(columns,source,where);
            var mutation=new Mutation(target,keys,mutations.ToArray(),sql);
            var parameters=dates.Select(date=>new SqlParameter(date.Name,new("datetime",typeof(DateTime)),true)).ToArray();
            var values=dates.ToDictionary(date=>date.Name,date=>(object?)date.Value,StringComparer.OrdinalIgnoreCase);
            apply(mutation,mutation.Evaluate(resources,this.query.Prepare(sql,tables.DatabaseName,parameters),values,options));
        }

        private static SqlServerTriggerProgram.Relation Target(Relation relation)=>new(relation.Name,relation.Schema??"dbo",relation.Alias);

        public override T ReadLast<T>(Relation[] relations,Func<Row,bool> condition,Func<Row,T> select){
            T result=default!;
            foreach(var row in this.ReadRows(relations)){
                if(condition(row)){result=select(row);}
            }
            return result;
        }

        public override void Update(Relation table,Relation source,Func<Row,bool> condition,Action<Row> write){
            var target=new SqlServerTriggerProgram.Relation(table.Name,table.Schema??"dbo",table.Alias);
            var keys=tables.Keys(target).ToArray();
            if(keys.Length==0){throw new SqlQueryException("A trigger update requires a primary key.",40515);}
            using var seen=new BufferedKeys<object?[]>(resources,keyComparer);
            using var stagedKeys=new global::Seamless.Collections.Persisted.ScopedBufferedSequence<object?[]>(resources);
            using var stagedValues=new global::Seamless.Collections.Persisted.ScopedBufferedSequence<object?[]>(resources);
            string[]? columns=null;
            foreach(var row in this.ReadRows([table,source])){
                if(!condition(row)){continue;}
                var key=keys.Select(name=>row.Get<object?>(name,table.Alias??table.Name,table.Schema)).ToArray();
                if(seen.Contains(key)){continue;}
                write(row);
                if(row.Writes.Count==0){continue;}
                columns??=row.Writes.Keys.ToArray();
                if(columns.Length!=row.Writes.Count||columns.Any(name=>!row.Writes.ContainsKey(name))){
                    throw new SqlQueryException("Trigger update columns must be the same for all affected rows.",40515);
                }
                seen.Add(key);
                stagedKeys.Append(key);
                stagedValues.Append(columns.Select(name=>row.Writes[name]).ToArray());
            }
            if(columns is null){return;}
            stagedKeys.Seal();
            stagedValues.Seal();
            apply(new(target,keys,columns.Select(static name=>new MutationColumn(name)).ToArray(),string.Empty),
                stagedKeys.Zip(stagedValues));
        }

        private IEnumerable<TriggerRow> ReadRows(Relation[] relations){
            var columns=new List<Column>();
            var select=new List<string>();
            var sources=new List<string>();
            for(var ordinal=0;ordinal<relations.Length;ordinal++){
                var relation=relations[ordinal];
                var schema=relation.Schema??"dbo";
                var table=tables.FindTable(new(tables.DatabaseName,schema,relation.Name))
                    ??throw new SqlQueryException($"Trigger table is unavailable: {schema}.{relation.Name}",208);
                var alias=Quote("r"+ordinal.ToString(CultureInfo.InvariantCulture));
                sources.Add(Quote(schema)+"."+Quote(relation.Name)+" AS "+alias);
                foreach(var column in table.Columns){
                    select.Add(alias+"."+Quote(column.Name)+" AS "+Quote("c"+columns.Count.ToString(CultureInfo.InvariantCulture)));
                    columns.Add(new(column.Name,relation.Alias??relation.Name,schema));
                }
            }
            var sql="SELECT "+string.Join(",",select)+" FROM "+string.Join(",",sources);
            foreach(var values in this.query.Prepare(sql,tables.DatabaseName).Execute(options:options).Rows){
                yield return new(columns,values);
            }
        }

        private static string Quote(string identifier)=>"["+identifier.Replace("]","]]",StringComparison.Ordinal)+"]";
        private sealed record Column(string Name,string Qualifier,string Schema);

        private sealed class TriggerRow(List<Column> columns,object?[] values):Row{
            internal Dictionary<string,object?> Writes{get;}=new(StringComparer.OrdinalIgnoreCase);

            public override T Get<T>(string column,string? table=null,string? schema=null){
                var found=-1;
                for(var i=0;i<columns.Count;i++){
                    var item=columns[i];
                    if(!Same(item.Name,column)||table is not null&&!Same(item.Qualifier,table)||schema is not null&&!Same(item.Schema,schema)){continue;}
                    if(found>=0){throw new SqlQueryException("Ambiguous trigger column: "+column,209);}
                    found=i;
                }
                if(found<0){throw new SqlQueryException("Unknown trigger column: "+column,207);}
                var value=values[found];
                if(value is null){return default!;}
                if(value is T typed){return typed;}
                return (T)Convert.ChangeType(value,Nullable.GetUnderlyingType(typeof(T))??typeof(T),CultureInfo.InvariantCulture);
            }

            public override void Set<T>(string column,T value)=>this.Writes.Add(column,value);

            public override int? XmlExists(string column,string? table,string? schema,string xmlNamespace,params string[] path){
                var xml=this.Get<string?>(column,table,schema);
                if(xml is null){return null;}
                return QueryBinder.XmlExists(xml,SqlServerTriggerSource.XmlExistQuery(xmlNamespace,path))==true?1:0;
            }

            public override void InsertFirstXml(string column,string xmlNamespace,string[] path,string name,string value){
                // UPDATE の先頭ソースは更新対象表。列名が遷移表と重複しても対象側を使う。
                var target=columns[0];
                var xml=this.Get<string?>(column,target.Qualifier,target.Schema);
                this.Set(column,new XmlAdjustment(xmlNamespace,path,false,null,name,value).Adjust(xml,null));
            }

            private static bool Same(string left,string right)=>string.Equals(left,right,StringComparison.OrdinalIgnoreCase);
        }
    }
}
