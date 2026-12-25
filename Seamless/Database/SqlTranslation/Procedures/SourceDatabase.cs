using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;
namespace Seamless.Database.SqlTranslation;

/// <summary>取り込み元の目録から、手続きの変換が確かめる事を求める。主キーと、文が読む表・書く表。</summary>
internal sealed class SourceDatabase(DatabaseCatalog catalog){
    private static readonly StringComparer comparer=StringComparer.OrdinalIgnoreCase;
    private readonly Dictionary<string,TableCatalog> tables=Index(catalog.Schemas.SelectMany(static schema=>schema.Tables.Select(table=>(schema.Name,table.Name,table))));
    private readonly Dictionary<string,ViewCatalog> views=Index(catalog.Schemas.SelectMany(static schema=>schema.Views.Select(view=>(schema.Name,view.Name,view))));
    private readonly Dictionary<string,RoutineCatalog> procedures=Index(catalog.Schemas.SelectMany(static schema=>
        schema.Routines.Where(static routine=>routine.Kind==RoutineKind.StoredProcedure).Select(routine=>(schema.Name,routine.Name,routine))));

    private static Dictionary<string,T> Index<T>(IEnumerable<(string Schema,string Name,T Value)> items){
        var result=new Dictionary<string,T>(comparer);
        foreach(var (schema,name,value) in items){result.TryAdd(Key(schema,name),value);}
        return result;
    }
    private static string Key(string schema,string name)=>schema+"\0"+name;
    /// <summary>表の名前を、読める形にする。</summary>
    internal static string Describe(string key)=>key.Replace('\0','.');

    /// <summary>整数の列だけの主キー。無ければ null。</summary>
    internal IReadOnlyList<string>? IntegralKey(CatalogRelation relation)=>
        !relation.IsView&&this.tables.TryGetValue(Key(relation.Schema,relation.Name),out var table)&&table.PrimaryKey?.Columns is{Count:>0} columns
            &&columns.All(key=>table.Columns.Any(column=>comparer.Equals(column.Name,key.Name)
                &&column is{ComputedDefinition:null,IsSynthetic:false,Type:{IsNullable:false,SqlTypeName:"tinyint" or "smallint" or "int" or "bigint"}}))
            ?[..columns.Select(static column=>column.Name)]:null;

    /// <summary>問い合わせが読む表。調べきれない物があれば null。</summary>
    internal HashSet<string>? Reads(TSqlFragment fragment,string schema)=>this.Reads(fragment,schema,new(comparer));
    private HashSet<string>? Reads(TSqlFragment fragment,string schema,HashSet<string> visited){
        var used=new Uses();
        fragment.Accept(used);
        if(used.UnknownRead){return null;}
        var result=new HashSet<string>(comparer);
        foreach(var name in used.Tables){
            if(name.Identifiers.Count==1&&used.Named.ContainsKey(name.BaseIdentifier.Value)){continue;}
            if(name.ServerIdentifier is not null||name.DatabaseIdentifier is not null){return null;}
            var owner=name.SchemaIdentifier?.Value??schema;
            var key=Key(owner,name.BaseIdentifier.Value);
            if(this.tables.ContainsKey(key)){result.Add(key);continue;}
            if(!this.views.TryGetValue(key,out var view)||view.Definition is null||Parse(view.Definition) is not{} definition){return null;}
            if(!visited.Add(key)){continue;}
            // ビューの定義は、作る文の名前も表の名前と同じ形で持つ。中の問い合わせだけを見る。
            if(definition is not TSqlScript{Batches:[{Statements:[ViewStatementBody{SelectStatement:{} body}]}]}||this.Reads(body,owner,visited) is not{} inner){return null;}
            result.UnionWith(inner);
        }
        return result;
    }

    /// <summary>文が書く表。外部キーに付いて変わる表と、呼んだ手続きが書く表も含む。調べきれない物があれば null。</summary>
    internal HashSet<string>? Writes(IEnumerable<TSqlStatement> statements,string schema){
        var changed=new HashSet<string>(comparer);
        var all=new HashSet<string>(comparer);
        if(!this.Collect(statements,schema,all,changed,new(comparer))){return null;}
        if(all.Any(key=>this.tables[key].Triggers.Any(static trigger=>!trigger.IsDisabled))){return null;}
        var pending=new Stack<string>(changed);
        while(pending.TryPop(out var parent)){
            foreach(var (child,table) in this.tables){
                foreach(var key in table.ForeignKeys){
                    if(key.IsDisabled||!comparer.Equals(Key(key.ReferencedSchema,key.ReferencedTable),parent)||Quiet(key.DeleteAction)&&Quiet(key.UpdateAction)){continue;}
                    if(table.Triggers.Any(static trigger=>!trigger.IsDisabled)){return null;}
                    if(changed.Add(child)){pending.Push(child);}
                }
            }
        }
        all.UnionWith(changed);
        return all;
        static bool Quiet(string action)=>action.Replace('_',' ').Equals("NO ACTION",StringComparison.OrdinalIgnoreCase);
    }
    // changed は、更新か削除をする表。追加だけの表では、外部キーに付いて変わる行は無い。
    private bool Collect(IEnumerable<TSqlStatement> statements,string schema,HashSet<string> all,HashSet<string> changed,HashSet<string> visited){
        var used=new Uses();
        foreach(var statement in statements){statement.Accept(used);}
        if(used.UnknownWrite){return false;}
        foreach(var (target,adds) in used.Written){
            if(target.BaseIdentifier.Value.StartsWith('#')){continue;}
            if(target.ServerIdentifier is not null||target.DatabaseIdentifier is not null){return false;}
            var key=Key(target.SchemaIdentifier?.Value??schema,target.BaseIdentifier.Value);
            if(!this.tables.ContainsKey(key)){return false;}
            all.Add(key);
            if(!adds){changed.Add(key);}
        }
        foreach(var name in used.Called){
            var owner=name.SchemaIdentifier?.Value??schema;
            var key=Key(owner,name.BaseIdentifier.Value);
            if(name.ServerIdentifier is not null||name.DatabaseIdentifier is not null
                ||!this.procedures.TryGetValue(key,out var routine)||routine.Definition is null){return false;}
            if(!visited.Add(key)){continue;}
            if(Parse(routine.Definition) is not TSqlScript{Batches:[{Statements:[ProcedureStatementBody{StatementList:{} body}]}]}
                ||!this.Collect(body.Statements,owner,all,changed,visited)){return false;}
        }
        return true;
    }
    private static TSqlFragment? Parse(string definition){
        using var reader=new StringReader(definition);
        var script=new TSql180Parser(true).Parse(reader,out var errors);
        return errors.Count==0?script:null;
    }

    private sealed class Uses:TSqlFragmentVisitor{
        internal List<SchemaObjectName> Tables{get;}=[];
        internal Dictionary<string,CommonTableExpression> Named{get;}=new(comparer);
        internal List<(SchemaObjectName Target,bool Adds)> Written{get;}=[];
        internal List<SchemaObjectName> Called{get;}=[];
        internal bool UnknownRead{get;private set;}
        internal bool UnknownWrite{get;private set;}

        public override void Visit(NamedTableReference node)=>this.Tables.Add(node.SchemaObject);
        public override void Visit(CommonTableExpression node)=>this.Named[node.ExpressionName.Value]=node;
        public override void Visit(FunctionCall node)=>this.UnknownRead|=node.CallTarget is not null;
        public override void Visit(SchemaObjectFunctionTableReference node)=>this.UnknownRead=true;
        public override void Visit(OpenRowsetTableReference node)=>this.UnknownRead=true;
        public override void Visit(OpenQueryTableReference node)=>this.UnknownRead=true;
        public override void Visit(AdHocTableReference node)=>this.UnknownRead=true;
        public override void Visit(TruncateTableStatement node)=>this.UnknownWrite=true;
        public override void Visit(ExecuteSpecification node){
            if(node.ExecutableEntity is ExecutableProcedureReference{ProcedureReference:{ProcedureVariable:null,ProcedureReference.Name:{} name}}&&node.LinkedServer is null){this.Called.Add(name);}
            else{this.UnknownWrite=true;}
        }
        public override void Visit(OutputIntoClause node){
            if(node.IntoTable is NamedTableReference table){this.Written.Add((table.SchemaObject,true));}
        }
        public override void Visit(StatementWithCtesAndXmlNamespaces node){
            // 直す表は、FROM の別名か、WITH の名前で書いてあることがある。
            var (target,from)=node switch{
                InsertStatement insert=>(insert.InsertSpecification.Target,null),
                UpdateStatement update=>(update.UpdateSpecification.Target,update.UpdateSpecification.FromClause),
                DeleteStatement delete=>(delete.DeleteSpecification.Target,delete.DeleteSpecification.FromClause),
                MergeStatement merge=>(merge.MergeSpecification.Target,(FromClause?)null),
                _=>(null,null)
            };
            if(target is null or VariableTableReference){return;}
            if(target is not NamedTableReference{SchemaObject:{} name}){this.UnknownWrite=true;return;}
            if(name.Identifiers.Count==1){
                var aliases=new Uses.Aliases();
                from?.Accept(aliases);
                if(aliases.Found.TryGetValue(name.BaseIdentifier.Value,out var source)){name=source;}
                var definition=name.Identifiers.Count!=1?null:node.WithCtesAndXmlNamespaces?.CommonTableExpressions.FirstOrDefault(item=>comparer.Equals(item.ExpressionName.Value,name.BaseIdentifier.Value));
                if(definition is not null){
                    var inner=new Uses();
                    definition.QueryExpression.Accept(inner);
                    // 中の表のどれかへ書く。名前がさらに WITH の名前なら、調べない。
                    if(inner.Tables.Any(table=>table.Identifiers.Count==1&&node.WithCtesAndXmlNamespaces!.CommonTableExpressions.Any(item=>comparer.Equals(item.ExpressionName.Value,table.BaseIdentifier.Value)))){this.UnknownWrite=true;}
                    this.Written.AddRange(inner.Tables.Select(static table=>(table,false)));
                    return;
                }
            }
            this.Written.Add((name,node is InsertStatement));
        }
        private sealed class Aliases:TSqlFragmentVisitor{
            internal Dictionary<string,SchemaObjectName> Found{get;}=new(comparer);
            public override void Visit(NamedTableReference node){if(node.Alias is{} alias){this.Found[alias.Value]=node.SchemaObject;}}
        }
    }
}
