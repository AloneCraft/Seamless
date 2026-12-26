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
    // 表の変数と一時表。
    private static string Local(string name)=>Key("",name);
    /// <summary>表の名前を、読める形にする。</summary>
    internal static string Describe(string key)=>key.TrimStart('\0').Replace('\0','.');

    /// <summary>整数の列だけの主キー。無ければ null。</summary>
    internal IReadOnlyList<string>? IntegralKey(CatalogRelation relation)=>
        !relation.IsView&&this.tables.TryGetValue(Key(relation.Schema,relation.Name),out var table)&&table.PrimaryKey?.Columns is{Count:>0} columns
            &&columns.All(key=>table.Columns.Any(column=>comparer.Equals(column.Name,key.Name)
                &&column is{ComputedDefinition:null,IsSynthetic:false,Type:{IsNullable:false,SqlTypeName:"tinyint" or "smallint" or "int" or "bigint"}}))
            ?[..columns.Select(static column=>column.Name)]:null;

    /// <summary>番号を出す順序。無ければ null。</summary>
    internal SqlSequenceDefinition? Sequence(string schema,string name)=>
        catalog.ImportedSqlSequences?.FirstOrDefault(item=>comparer.Equals(item.Schema,schema)&&comparer.Equals(item.Name,name));

    /// <summary>番号を自動で付ける列か。</summary>
    internal bool IsNumbered(CatalogRelation relation,string column)=>
        !this.tables.TryGetValue(Key(relation.Schema,relation.Name),out var table)||table.Columns.Any(item=>comparer.Equals(item.Name,column)&&item.IsIdentity);

    /// <summary>番号を自動で付ける列がある表か。</summary>
    internal bool HasNumber(CatalogRelation relation)=>
        this.tables.TryGetValue(Key(relation.Schema,relation.Name),out var table)&&table.Columns.Any(static column=>column.IsIdentity);

    /// <summary>この表のほかの表に、SET IDENTITY_INSERT を使うことがあるか。呼んだ手続きの中も見る。</summary>
    internal bool AllowsNumbersElsewhere(TSqlFragment body,string schema,string table){
        var visited=new HashSet<string>(comparer);
        return Elsewhere(body,schema,true);

        bool Elsewhere(TSqlFragment part,string schema,bool own){
            var used=new Uses();
            part.Accept(used);
            if(used.UnknownCall||used.Numbered.Any(name=>!own||!comparer.Equals(name.BaseIdentifier.Value,table))){return true;}
            foreach(var name in used.Called){
                var (inner,owner,key)=this.Body(name,schema);
                if(inner is null||visited.Add(key)&&Elsewhere(inner,owner,false)){return true;}
            }
            return false;
        }
    }

    /// <summary>呼んだ手続きが同じ一時表を使うことがあれば、その理由。</summary>
    internal string? Disturbs(TSqlFragment body,string schema,string table)=>this.Disturbs(body,schema,table,null,new(comparer));
    private string? Disturbs(TSqlFragment body,string schema,string table,string? procedure,HashSet<string> visited){
        var used=new Uses();
        body.Accept(used);
        var place=procedure is null?"手続きの中":"呼んだ手続き "+procedure;
        if(procedure is not null&&used.Tables.Concat(used.Written.Select(static item=>item.Target)).Any(name=>comparer.Equals(name.BaseIdentifier.Value,table))){return $"{place}が、同じ名前の一時表を使うためです。";}
        if(used.UnknownCall){return $"{place}に、文字列で組み立てた SQL の実行か、調べられない呼び出しがあるためです。";}
        foreach(var name in used.Called){
            var (inner,owner,key)=this.Body(name,schema);
            if(inner is null){return $"呼んだ手続き {name.BaseIdentifier.Value} の中を調べられないためです。";}
            if(visited.Add(key)&&this.Disturbs(inner,owner,table,Describe(key),visited) is{} reason){return reason;}
        }
        return null;
    }

    // 呼んだ手続きの本体。調べられなければ null。
    private (StatementList? Body,string Schema,string Key) Body(SchemaObjectName name,string schema){
        var owner=name.SchemaIdentifier?.Value??schema;
        var key=Key(owner,name.BaseIdentifier.Value);
        return(name.ServerIdentifier is null&&name.DatabaseIdentifier is null&&this.procedures.TryGetValue(key,out var routine)&&routine.Definition is{} definition
            &&Parse(definition) is TSqlScript{Batches:[{Statements:[ProcedureStatementBody{StatementList:{} body}]}]}?body:null,owner,key);
    }

    /// <summary>問い合わせが読む表。調べきれない物があれば null。</summary>
    internal HashSet<string>? Reads(TSqlFragment fragment,string schema)=>this.Reads(fragment,schema,new(comparer));
    private HashSet<string>? Reads(TSqlFragment fragment,string schema,HashSet<string> visited){
        var used=new Uses();
        fragment.Accept(used);
        if(used.UnknownRead){return null;}
        var result=new HashSet<string>(used.Locals.Select(Local),comparer);
        foreach(var name in used.Tables){
            if(name.BaseIdentifier.Value.StartsWith('#')){result.Add(Local(name.BaseIdentifier.Value));continue;}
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
        if(all.Any(key=>this.tables.TryGetValue(key,out var table)&&table.Triggers.Any(static trigger=>!trigger.IsDisabled))){return null;}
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
        // 呼んだ手続きの表の変数は、同じ名前でも別の表。一時表は、呼び出し側の物を書くことがある。
        if(visited.Count==0){all.UnionWith(used.WrittenLocals.Select(Local));}
        foreach(var (target,adds) in used.Written){
            if(target.BaseIdentifier.Value.StartsWith('#')){all.Add(Local(target.BaseIdentifier.Value));continue;}
            if(target.ServerIdentifier is not null||target.DatabaseIdentifier is not null){return false;}
            var key=Key(target.SchemaIdentifier?.Value??schema,target.BaseIdentifier.Value);
            if(!this.tables.ContainsKey(key)){return false;}
            all.Add(key);
            if(!adds){changed.Add(key);}
        }
        foreach(var name in used.Called){
            var (body,owner,key)=this.Body(name,schema);
            if(body is null||visited.Add(key)&&!this.Collect(body.Statements,owner,all,changed,visited)){return false;}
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
        internal List<string> Locals{get;}=[];
        internal List<string> WrittenLocals{get;}=[];
        internal List<SchemaObjectName> Numbered{get;}=[];
        internal bool UnknownCall{get;private set;}
        internal bool UnknownRead{get;private set;}
        internal bool UnknownWrite{get;private set;}

        public override void Visit(NamedTableReference node)=>this.Tables.Add(node.SchemaObject);
        public override void Visit(VariableTableReference node)=>this.Locals.Add(node.Variable.Name);
        public override void Visit(SetIdentityInsertStatement node)=>this.Numbered.Add(node.Table);
        public override void Visit(CommonTableExpression node)=>this.Named[node.ExpressionName.Value]=node;
        public override void Visit(FunctionCall node)=>this.UnknownRead|=node.CallTarget is not null;
        public override void Visit(SchemaObjectFunctionTableReference node)=>this.UnknownRead=true;
        public override void Visit(OpenRowsetTableReference node)=>this.UnknownRead=true;
        public override void Visit(OpenQueryTableReference node)=>this.UnknownRead=true;
        public override void Visit(AdHocTableReference node)=>this.UnknownRead=true;
        public override void Visit(TruncateTableStatement node){
            if(node.TableName is{BaseIdentifier.Value:['#',..]} name){this.Written.Add((name,false));}
            else{this.UnknownWrite=true;}
        }
        public override void Visit(ExecuteSpecification node){
            if(node.ExecutableEntity is ExecutableProcedureReference{ProcedureReference:{ProcedureVariable:null,ProcedureReference.Name:{} name}}&&node.LinkedServer is null){this.Called.Add(name);}
            else{this.UnknownWrite=this.UnknownCall=true;}
        }
        public override void Visit(OutputIntoClause node){
            if(node.IntoTable is VariableTableReference variable){this.WrittenLocals.Add(variable.Variable.Name);}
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
            if(target is VariableTableReference variable){this.WrittenLocals.Add(variable.Variable.Name);}
            if(target is null or VariableTableReference){return;}
            if(target is not NamedTableReference{SchemaObject:{} name}){this.UnknownWrite=true;return;}
            if(name.Identifiers.Count==1){
                // 別名が表の変数を指すこともある。どれか分からなければ、読む物を全部書くとみなす。
                if(from is not null){
                    var inside=new Uses();
                    from.Accept(inside);
                    this.WrittenLocals.AddRange(inside.Locals);
                }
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
