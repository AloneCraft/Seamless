using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.SqlServer;
namespace Seamless.Database.SqlTranslation;

// 手続きの中だけの表。表の変数(@t)は TableVariable、一時表(#t)は TemporaryTable の変数にする。行の型は、手続きのクラスの中に宣言する。
// 本物と同じにできない形は断る。
internal sealed partial class ProcedureTranslator{
    private const string WorkSpace="global::Seamless.Database.SqlServer.Functions.";

    /// <param name="Default">列を書かない INSERT で入る値。</param>
    /// <param name="Problem">SELECT … INTO で作った列に、後から書けない理由。</param>
    /// <param name="Number">番号を自動で付ける列なら、最初の番号と、増やす数。</param>
    private sealed record WorkColumn(CatalogColumn Column,ScalarExpression? Default=null,string? Problem=null,(decimal Start,decimal Step)? Number=null);
    /// <param name="Owner">一時表を作った文の並び。その並びの外では使えない。表の変数なら null。</param>
    /// <param name="Rows">行の並びを読む式。</param>
    private sealed record WorkTable(string Local,string Rows,CatalogRelation Relation,IReadOnlyList<WorkColumn> Columns,IReadOnlyList<IReadOnlyList<string>> Keys,IList<TSqlStatement>? Owner){
        /// <summary>表の型から作った表なら、その型。</summary>
        internal Rdbms.SqlTableTypeDefinition? Type{get;init;}
    }

    private readonly Dictionary<string,WorkTable> works=new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(ProcedureClass Owner,string Name,string Text)> rowTypes=[];
    private ProcedureClass OwnClass=>this.catalog.ProcedureClasses[this.routine.SchemaName];
    // いま中にいる TRY。CATCH の中では外側の物だけになる。
    private readonly Stack<TryCatchStatement> tries=[];
    // いま訳している文の並び。
    private IList<TSqlStatement> current=[];

    private static string? WorkName(TableReference reference)=>reference switch{
        VariableTableReference variable=>variable.Variable.Name,
        NamedTableReference{SchemaObject.BaseIdentifier.Value:var name} when name.StartsWith('#')=>name,
        _=>null
    };
    private static bool IsWorkTable(TableReference reference)=>WorkName(reference) is not null;
    private WorkTable FindWork(string name,TSqlFragment at)=>this.works.TryGetValue(name,out var work)?work:throw Unsupported(at,name.StartsWith('@')
        ?$"表の変数 {name} が、この場所では宣言されていません。":$"一時表 {name} を、作った並びの外 (IF や TRY の外など) か、作る前に使う形は変換できません。");
    private (CatalogRelation Relation,string Source) FindWorkTable(string name,TableReference at){
        var work=this.FindWork(name,at);
        return(work.Relation,work.Rows);
    }
    private IReadOnlyList<string>? WorkKey(TableReference reference)=>WorkName(reference) is{} name&&this.works.TryGetValue(name,out var work)
        ?work.Keys.FirstOrDefault(key=>key.All(column=>!work.Columns.First(item=>item.Column.Name==column).Column.IsNullable)):null;

    // ---- 作る・消す ----
    /// <summary>並びの中の、表の変数と一時表を作る文と消す文を訳す。それ以外の文なら false。</summary>
    private bool WorkStatement(IList<TSqlStatement> statements,int index,Position position){
        this.current=statements;
        switch(statements[index]){
            case DeclareTableVariableStatement{Body:{Definition:{} definition} body} declaration:{
                if(position.Reads){throw Unsupported(statements[index+1],"表の変数の宣言のすぐ後で、前の文の @@ROWCOUNT か @@ERROR を読む形は変換できません。");}
                var name=body.VariableName.Value;
                if(this.works.ContainsKey(name)){throw Unsupported(declaration,$"表の変数 {name} を2度宣言しています。");}
                this.PlaceVariable(this.DeclareWork(name,definition,null,declaration),position);
                return true;
            }
            case CreateTableStatement{SchemaObjectName.BaseIdentifier.Value:var name,Definition:{} definition} create when name.StartsWith('#'):
                if(create.SelectStatement is not null||create.AsFileTable||create.AsNode||create.AsEdge||create.Options.Count!=0){throw Unsupported(create,"一時表のこの作り方は変換できません。");}
                this.CheckTemporary(name,create);
                this.Line(this.DeclareWork(name,definition,statements,create));
                if(position.Reads){this.Line($"{Window}.Complete(0);");}
                return true;
            case DropTableStatement{Objects:{Count:>0} objects} drop when objects.All(static item=>item.BaseIdentifier.Value.StartsWith('#')):
                foreach(var item in objects){
                    var name=item.BaseIdentifier.Value;
                    if(!this.works.TryGetValue(name,out var work)){throw Unsupported(drop,$"この並びで作っていない一時表 {name} を消す形は変換できません。呼び出し側の一時表を消すことがあります。");}
                    if(!ReferenceEquals(work.Owner,statements)){throw Unsupported(drop,$"一時表 {name} を、作った並びと別の並び (IF や TRY の中など) で消す形は変換できません。");}
                    this.works.Remove(name);
                }
                if(position.Reads){throw Unsupported(statements[index+1],"一時表を消したすぐ後で、前の文の @@ROWCOUNT か @@ERROR を読む形は変換できません。");}
                return true;
            default:return false;
        }
    }
    // 繰り返しの中で宣言しても、表は1つで、行は残る。
    private void PlaceVariable(string text,Position position){
        if(position.Top){this.Line(text);}
        else{this.hoisted.Append("    ").Append(text).Append('\n');}
    }
    private void LeaveWorkTables(IList<TSqlStatement> statements){
        foreach(var name in this.works.Where(item=>ReferenceEquals(item.Value.Owner,statements)).Select(static item=>item.Key).ToArray()){this.works.Remove(name);}
    }
    private void CheckTemporary(string name,TSqlStatement at){
        if(name.StartsWith("##",StringComparison.Ordinal)){throw Unsupported(at,$"ほかの接続からも見える一時表 {name} は変換できません。");}
        if(this.works.ContainsKey(name)){throw Unsupported(at,$"一時表 {name} を2度作っています。");}
        if(this.loops>0){throw Unsupported(at,$"繰り返しの中で一時表 {name} を作る形は変換できません。2回目に、もうあるというエラーになることがあります。");}
        if(this.database is null){throw Unsupported(at,"呼ぶ手続きを調べられないため、一時表は変換できません。");}
        // 取引の中で作ると、取り消したときに表ごと無くなる。その後で使ったエラーは、同じ手続きの TRY では受け取れない。
        if(Before<TransactionStatement>.In(this.procedure,at)){throw Unsupported(at,$"取引の文の後で一時表 {name} を作る形は変換できません。取り消すと表ごと無くなることがあります。取引の前で作ってください。");}
        if(this.database.Disturbs(this.procedure.StatementList,this.catalog.DefaultSchema,name) is{} reason){throw Unsupported(at,$"一時表 {name} は変換できません。{reason}");}
    }

    private string DeclareWork(string name,TableDefinition definition,IList<TSqlStatement>? owner,TSqlStatement at){
        if(definition.Indexes.Count!=0||definition.SystemTimePeriod is not null){throw Unsupported(at,$"索引や期間を付けた {name} は変換できません。");}
        var (columns,keys,checks)=this.ReadTable(name,definition,owner is not null);
        var work=this.AddWork(name,columns,keys,owner,at);
        var broken=checks.Select(check=>{
            var clock=new ClockUsage();
            check.Accept(clock);
            if(clock.Count!=0||References.In(check).Random||ReadsTables.In(check)){throw Unsupported(check,"現在の日時や関数を使う検査の条件は、まだ変換できません。");}
            var target=owner is null?new VariableTableReference{Variable=new(){Name=name}}:(TableReference)new NamedTableReference{SchemaObject=new(){Identifiers={new(){Value=name}}}};
            var bound=this.BindTarget(target,new(){SearchCondition=new BooleanNotExpression{Expression=new BooleanParenthesisExpression{Expression=check}}},[]);
            var (row,predicate,_)=this.emitter.TargetRow(bound);
            return $"{row}=>{predicate}";
        }).ToArray();
        return this.WorkDeclaration(name,work,broken);
    }
    private (List<WorkColumn> Columns,List<IReadOnlyList<string>> Keys,List<BooleanExpression> Checks) ReadTable(string name,TableDefinition definition,bool temporary){
        var columns=new List<WorkColumn>();
        var keys=new List<IReadOnlyList<string>>();
        var checks=new List<BooleanExpression>();
        foreach(var column in definition.ColumnDefinitions){columns.Add(this.ReadColumn(name,column,keys,checks,temporary));}
        foreach(var constraint in definition.TableConstraints){Constraint(constraint,null);}
        for(var index=0;index<columns.Count;index++){
            // 主キーの列は、NULL を許さない。
            if(definition.TableConstraints.OfType<UniqueConstraintDefinition>().Any(key=>key.IsPrimaryKey&&key.Columns.Any(item=>Same(Last(item.Column),columns[index].Column.Name)))){
                columns[index]=columns[index] with{Column=columns[index].Column with{IsNullable=false}};
            }
        }
        return(columns,keys,checks);

        void Constraint(ConstraintDefinition constraint,string? column){
            switch(constraint){
                case UniqueConstraintDefinition{IndexOptions.Count:0,FileStreamOn:null,Columns:{Count:>0} key}:
                    keys.Add([..key.Select(item=>columns.FirstOrDefault(known=>Same(known.Column.Name,Last(item.Column)))?.Column.Name??throw Unsupported(constraint,$"列 {Last(item.Column)} がありません。"))]);
                    break;
                case CheckConstraintDefinition{NotForReplication:false,CheckCondition:{} condition}:checks.Add(condition);break;
                default:throw Unsupported(constraint,$"{name} のこの決まりは変換できません。");
            }
        }
        static string Last(ColumnReferenceExpression column)=>column.MultiPartIdentifier?.Identifiers[^1].Value??"";
    }
    private WorkColumn ReadColumn(string table,ColumnDefinition column,List<IReadOnlyList<string>> keys,List<BooleanExpression> checks,bool temporary){
        var name=column.ColumnIdentifier.Value;
        if(column.ComputedColumnExpression is not null){throw Unsupported(column,$"計算列 {table}.{name} は、まだ変換できません。");}
        if(column.IsRowGuidCol||column.Encryption is not null||column.GeneratedAlways is not null||column.IsMasked||column.IsHidden||column.StorageOptions is not null||column.Index is not null||column.DataType is null){
            throw Unsupported(column,$"列 {table}.{name} のこの指定は変換できません。");
        }
        var type=this.LocalType(column.DataType);
        if(type.Name is "xml" or "sql_variant" or "hierarchyid" or "geometry" or "geography"){throw Unsupported(column,$"型 {type.Name} の列 {table}.{name} は、まだ変換できません。");}
        if(SqlTypeRules.IsString(type)){
            if(column.Collation is{} collation&&!Same(collation.Value,"DATABASE_DEFAULT")){type=type with{Collation=collation.Value};}
            // 一時表の文字の列は、書かなければ、この DB ではなくサーバーの照合順序になる。
            else if(column.Collation is null&&temporary&&column.DataType is not UserDataTypeReference){
                if(this.catalog.TemporaryCollation is not{} server){
                    throw Unsupported(column,$"一時表の文字の列 {table}.{name} に COLLATE がありません。サーバーの照合順序で変わるため、COLLATE DATABASE_DEFAULT などを書いてください。");
                }
                // 取り込み元のサーバーの照合順序を書いておく。ほかの所で動かしても、答えが変わらない。
                if(!Same(server,this.catalog.DatabaseCollation)){type=type with{Collation=server};}
            }
        }
        (decimal,decimal)? number=null;
        if(column.IdentityOptions is{} identity){
            if(identity.IsIdentityNotForReplication||!(SqlTypeRules.IsInteger(type)&&type.Name!="bit"||SqlTypeRules.IsDecimal(type)&&type.Name is "decimal" or "numeric"&&type.Scale is null or 0&&type.Precision is null or<=28)){
                throw Unsupported(column,$"番号を自動で付ける列 {table}.{name} のこの形は変換できません。");
            }
            number=(Whole(identity.IdentitySeed),Whole(identity.IdentityIncrement));
        }
        // NULL を許すかを書かない列は、名前を付けた型なら、その型の決まりに従う。
        var nullable=number is null&&(column.DataType is not UserDataTypeReference named||this.catalog.AliasType(named,out _) is not{BaseType.IsNullable:false}||column.Constraints.Any(static constraint=>constraint is NullableConstraintDefinition{Nullable:true}));
        var fallback=column.DefaultConstraint?.Expression;
        foreach(var constraint in column.Constraints){
            switch(constraint){
                case NullableConstraintDefinition{Nullable:var allowed}:nullable&=allowed;break;
                case UniqueConstraintDefinition{IndexOptions.Count:0,FileStreamOn:null,Columns.Count:0} key:
                    keys.Add([name]);
                    nullable&=!key.IsPrimaryKey;
                    break;
                case CheckConstraintDefinition{NotForReplication:false,CheckCondition:{} condition}:checks.Add(condition);break;
                case DefaultConstraintDefinition{Expression:{} value}:fallback=value;break;
                default:throw Unsupported(constraint,$"列 {table}.{name} のこの決まりは変換できません。");
            }
        }
        if(fallback is not null&&!IsConstant(fallback)){throw Unsupported(fallback,$"列 {table}.{name} の既定値は、定数だけを変換できます。");}
        return new(new(name,name,type,nullable),fallback,null,number);

        static decimal Whole(ScalarExpression? value)=>value switch{
            null=>1,
            ParenthesisExpression inner=>Whole(inner.Expression),
            UnaryExpression{UnaryExpressionType:UnaryExpressionType.Negative} sign=>-Whole(sign.Expression),
            UnaryExpression{UnaryExpressionType:UnaryExpressionType.Positive} sign=>Whole(sign.Expression),
            Literal{Value:var text} when decimal.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var parsed)=>parsed,
            _=>throw Unsupported(value,"番号を自動で付ける列の、最初の番号と増やす数は、整数だけを変換できます。")
        };
        static bool IsConstant(ScalarExpression value)=>value switch{
            ParenthesisExpression inner=>IsConstant(inner.Expression),
            UnaryExpression sign=>IsConstant(sign.Expression),
            CastCall cast=>IsConstant(cast.Parameter),
            Literal and not DefaultLiteral=>true,
            _=>false
        };
    }
    // ---- 表の型 ----
    // 表の型ごとに、行の型を1つ作る。引数と表の変数の両方で使い、列とキーも行の型に持たせる。
    private const string TypeColumns="TableColumns";
    private const string TypeKeys="TableKeys";
    // この手続きで初めて使った表の型の、行の型の名前。
    private readonly Dictionary<(string Schema,string Name),string> typeRows=[];

    /// <summary>宣言に書いた型が表の型なら、その型。</summary>
    private Rdbms.SqlTableTypeDefinition? FindTableType(DataTypeReference reference){
        if(reference is not UserDataTypeReference{Name:{BaseIdentifier.Value:var name,DatabaseIdentifier:null,ServerIdentifier:null} written}){return null;}
        var found=this.catalog.TableTypes.Where(type=>Same(type.Name,name)&&(written.SchemaIdentifier is not{Value:var schema}||Same(type.Schema,schema))).ToArray();
        // スキーマを書かない名前は、手続きを作った利用者の既定のスキーマから探される。同じ名前が2つあると、どちらかは定義から分からない。
        return found.Length>1?throw Unsupported(reference,$"表の型 {name} が2つ以上あり、スキーマの名前が書いてないため、どれか分かりません。"):found.FirstOrDefault();
    }
    private WorkTable AddTyped(string name,Rdbms.SqlTableTypeDefinition type,string local,bool parameter,TSqlFragment at){
        var title=$"表の型 {type.Schema}.{type.Name}";
        if(type.UnsupportedReason is{} reason){throw Unsupported(at,$"{title} は変換できません。{reason}");}
        if(type.Shape is not{MemoryOptimized:false} shape){throw Unsupported(at,$"メモリ最適化の{title} は変換できません。");}
        string script;
        try{script=SqlServerSchemaScript.RenderTableType(type);}
        catch(InvalidDataException error){throw Unsupported(at,$"{title} は変換できません。{error.Message}");}
        using var reader=new StringReader(script);
        if(new TSql180Parser(true).Parse(reader,out var errors) is not TSqlScript{Batches:[{Statements:[CreateTypeTableStatement{Definition:{} definition}]}]}||errors.Count!=0){
            throw Unsupported(at,$"{title} の定義を読み取れません。");
        }
        List<WorkColumn> columns;
        List<IReadOnlyList<string>> keys;
        // 重なりを許す索引は、結果に関わらない。
        try{
            (var read,keys,_)=this.ReadTable(type.Name,definition,temporary:false);
            columns=[..Members(read)];
        }
        catch(TranslationUnsupportedException error){throw Unsupported(at,$"{title} は変換できません。{error.Message}");}
        var work=new WorkTable(local,parameter?local:local+".Rows",WorkRelation(name,this.TypeRow(type,columns,keys,at),columns,keys),columns,keys,null){Type=type};
        this.works.Add(name,work);
        return work;
    }
    private string TypeRow(Rdbms.SqlTableTypeDefinition type,IReadOnlyList<WorkColumn> columns,IReadOnlyList<IReadOnlyList<string>> keys,TSqlFragment at){
        var owner=this.catalog.ProcedureClasses[type.Schema];
        // 別のスキーマの型は、クラスの名前から書く。
        var path=ReferenceEquals(owner,this.OwnClass)?"":owner.Path+".";
        if(owner.TypeRows.TryGetValue(type.Name,out var known)||this.typeRows.TryGetValue((type.Schema,type.Name),out known)){return path+known;}
        if(columns.FirstOrDefault(static column=>column.Column.Name is TypeColumns or TypeKeys) is{} used){throw Unsupported(at,$"表の型 {type.Schema}.{type.Name} の列の名前 {used.Column.Name} は、行の型で使う名前と重なります。");}
        var name=this.RowType(owner,CSharpNames.Identifier(type.Name).TrimStart('@')+"Row",columns,
            $"[global::Seamless.Database.SqlName({CSharpNames.String(type.Name)})]\n",
            $"{{\n    public static readonly global::Seamless.Database.ResultColumn[] {TypeColumns}={ColumnTexts(columns)};\n    public static readonly string[][] {TypeKeys}={KeyTexts(keys)};\n}}");
        this.typeRows.Add((type.Schema,type.Name),name);
        return path+name;
    }
    // 列の名前は、行の型のプロパティの名前になる。そのまま使えない名前は少し変え、元の名前を [SqlName] に残す。
    private static WorkColumn[] Members(IEnumerable<WorkColumn> columns){
        var used=new HashSet<string>(["ToString","Equals","GetHashCode","GetType","Deconstruct","PrintMembers","Clone","MemberwiseClone","ReferenceEquals","Finalize"],StringComparer.Ordinal);
        WorkColumn[] result=[..columns];
        // 変えなくてよい名前を先に決める。
        bool[] plain=[..result.Select(column=>CSharpNames.Identifier(column.Column.Name).TrimStart('@')==column.Column.Name&&used.Add(column.Column.Name))];
        for(var index=0;index<result.Length;index++){
            var member=CSharpNames.Identifier(result[index].Column.Name);
            while(!plain[index]&&!used.Add(member.TrimStart('@'))){member=member.TrimStart('@')+"_";}
            result[index]=result[index] with{Column=result[index].Column with{CSharpName=member}};
        }
        return result;
    }
    private static string Member(CatalogColumn column)=>
        $"{(column.CSharpName.TrimStart('@')==column.Name?"":$"[property:global::Seamless.Database.SqlName({CSharpNames.String(column.Name)})]")}{SqlTypeRules.ClrType(column.Type)} {column.CSharpName}";
    private static bool Same(string? left,string right)=>string.Equals(left,right,StringComparison.OrdinalIgnoreCase);

    private WorkTable AddWork(string name,IReadOnlyList<WorkColumn> columns,IReadOnlyList<IReadOnlyList<string>> keys,IList<TSqlStatement>? owner,TSqlFragment at){
        if(columns.Select(static column=>column.Column.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=columns.Count){throw Unsupported(at,$"{name} に同じ名前の列が2つあります。");}
        columns=Members(columns);
        var local=this.Identifier(name.TrimStart('#'));
        var work=new WorkTable(local,local+".Rows",WorkRelation(name,this.RowType(name,columns),columns,keys),columns,keys,owner);
        this.works.Add(name,work);
        return work;
    }
    private static CatalogRelation WorkRelation(string name,string rowType,IReadOnlyList<WorkColumn> columns,IReadOnlyList<IReadOnlyList<string>> keys)=>
        new("",name,"",rowType,[..columns.Select(static column=>column.Column)]){InternalValues=true,IsWorkTable=true,WorkKeys=keys};
    // 1行の型。手続きと表の名前から付け、同じクラスのほかの名前と重ならないようにする。
    private string RowType(string table,IReadOnlyList<WorkColumn> columns){
        var local=table.TrimStart('#','@');
        return this.RowType(this.OwnClass,CSharpNames.Identifier(this.routine.Name).TrimStart('@')+CSharpNames.Identifier(char.ToUpperInvariant(local[0])+local[1..]).TrimStart('@')+"Row",columns,"",";");
    }
    private string RowType(ProcedureClass owner,string name,IReadOnlyList<WorkColumn> columns,string attributes,string body){
        while(owner.Members.Contains(name)||this.identifiers.Contains(name)||this.rowTypes.Any(type=>ReferenceEquals(type.Owner,owner)&&type.Name==name)||columns.Any(column=>column.Column.CSharpName.TrimStart('@')==name)){name+="_";}
        this.rowTypes.Add((owner,name,$"{attributes}public readonly record struct {name}({string.Join(",",columns.Select(static column=>Member(column.Column)))}){body}"));
        return name;
    }
    private string WorkDeclaration(string name,WorkTable work,IReadOnlyList<string> broken){
        var row=work.Relation.RowType;
        var (columns,keys)=work.Type is null?(ColumnTexts(work.Columns),KeyTexts(work.Keys)):($"{row}.{TypeColumns}",$"{row}.{TypeKeys}");
        var number=work.Columns.FirstOrDefault(static column=>column.Number is not null);
        return $"var {work.Local}=new {WorkSpace}{(name.StartsWith('#')?"TemporaryTable":"TableVariable")}<{row}>({Window},{CSharpNames.String(name)},{columns},{keys},[{string.Join(",",broken)}]"
            +(number is not{Column:var numbered,Number:var (start,step)}?"":string.Create(CultureInfo.InvariantCulture,$",({CSharpNames.String(numbered.Name)},{start},{step})"))+");";
    }
    private static string ColumnTexts(IReadOnlyList<WorkColumn> columns)=>
        $"[{string.Join(",",columns.Select(static column=>CSharpEmitter.ColumnText(column.Column.Name,column.Column.Type,column.Column.IsNullable)))}]";
    private static string KeyTexts(IReadOnlyList<IReadOnlyList<string>> keys)=>$"[{string.Join(",",keys.Select(static key=>$"[{string.Join(",",key.Select(CSharpNames.String))}]"))}]";
    // 1行を作る式の引数。values は、書く列の順に並んだ値。書かない列は null にする。
    private static string RowArguments(WorkTable work,IReadOnlyList<CatalogColumn> written,IReadOnlyList<string> values)=>
        string.Join(",",work.Columns.Select(column=>{
            for(var index=0;index<written.Count;index++){if(written[index]==column.Column){return values[index];}}
            return "null";
        }));
    // ---- 書く ----
    // 直す表が FROM の別名で書いてあれば、その表。
    private static TableReference UpdatedTable(TableReference target,FromClause? from){
        if(from is not{TableReferences:var tables}||target is not NamedTableReference{SchemaObject:{Identifiers.Count:1,BaseIdentifier.Value:var name}}){return target;}
        var found=new Aliased(name);
        foreach(var table in tables){table.Accept(found);}
        return found.Table??target;
    }
    private sealed class Aliased(string name):TSqlFragmentVisitor{
        internal TableReference? Table{get;private set;}
        // 副問い合わせの中の別名は、直す表ではない。
        public override void ExplicitVisit(QueryDerivedTable node){}
        public override void ExplicitVisit(ScalarSubquery node){}
        public override void Visit(TableReferenceWithAlias node){if(Same(node.Alias?.Value,name)){this.Table=node;}}
    }
    // FROM に書く表だけがあれば、その表と元の条件。ほかの表があれば、書く表だけの文に書き直す。
    private (TableReference Target,WhereClause? Where,IReadOnlyList<(ColumnReferenceExpression Column,ScalarExpression Value,ScalarExpression Original)>? Values) WorkWrite(UpdateDeleteSpecificationBase write){
        var written=UpdatedTable(write.Target,write.FromClause);
        if(write.FromClause is not{TableReferences:var tables}){return(written,write.WhereClause,null);}
        if(tables is [var only]&&Same(WorkName(only),WorkName(written)!)){return(only,write.WhereClause,null);}
        var result=this.Rewriter().Rewrite(write);
        return(result.Target,result.Where,result.Values);
    }
    private UpdateFromRewriter Rewriter()=>new(this.catalog,this.database,this.binder.NamedDefinition,this.WorkKey,
        reference=>WorkName(reference) is{} name?this.FindWork(name,reference).Relation:null);
    private void WriteWorkTable(TableReference written,Func<string> translate){
        const string functions="global::Seamless.Database.SqlServer.Functions.SystemFunctions";
        var (count,transaction)=(this.state["@@TRANCOUNT"],this.state["XACT_STATE"]);
        // 表の変数への書き込みは取引を作らないので、@@TRANCOUNT は変わらない。
        if(WorkName(written)!.StartsWith('#')){this.state["@@TRANCOUNT"]=new BoundLiteral($"(int?){functions}.TransactionCountInWrite({Window}.TransactionCount)",count.Type);}
        this.state["XACT_STATE"]=new BoundLiteral($"(short?){functions}.TransactionStateInWrite({Window}.TransactionState)",transaction.Type);
        try{this.Line($"{Window}.CompleteWrite({translate()});");}
        finally{(this.state["@@TRANCOUNT"],this.state["XACT_STATE"])=(count,transaction);}
    }
    /// <summary>番号の列へ、値を自分で書くかを切り替える。</summary>
    private void ExplicitNumbers(SetIdentityInsertStatement setting,Position position){
        if(position.Reads){throw Unsupported(setting,"SET IDENTITY_INSERT のすぐ後で、前の文の @@ROWCOUNT か @@ERROR を読む形は変換できません。");}
        var allow=setting.IsOn?"true":"false";
        var name=setting.Table.BaseIdentifier.Value;
        if(!name.StartsWith('#')){
            var (relation,target)=this.WriteTarget(new NamedTableReference{SchemaObject=setting.Table});
            if(this.database?.HasNumber(relation)!=true){throw Unsupported(setting,$"表 {relation.Schema}.{relation.Name} に、番号を自動で付ける列が見つかりません。");}
            this.Line($"{Window}.AllowExplicitIdentity({target},{allow});");
            return;
        }
        var work=this.FindWork(name,setting);
        if(work.Columns.All(static column=>column.Number is null)){throw Unsupported(setting,$"一時表 {name} に、番号を自動で付ける列がありません。");}
        // ON にできる表は1つだけ。ほかの表と重なるとエラーになる動きを、一時表では表せない。
        if(this.database!.AllowsNumbersElsewhere(this.procedure.StatementList,this.catalog.DefaultSchema,name)){throw Unsupported(setting,$"一時表 {name} のほかの表にも SET IDENTITY_INSERT を使う手続きと、そのような手続きを呼ぶ形は変換できません。");}
        this.Line($"{work.Local}.AllowExplicitIdentity({allow});");
    }
    // 値の計算に失敗した INSERT は、そこまでの番号を使う。いくつ使ったかを表せないので、その後の番号が見える形を断る。
    private void CheckNumbersAfterFailure(TryCatchStatement block,string name,TSqlFragment at){
        var writes=new NumberedWrites(name);
        this.procedure.Accept(writes);
        if(writes.Found.Any(offset=>offset>=End(block.TryStatements))||this.retried){
            throw Unsupported(at,$"TRY の中で、番号を自動で付ける列のある {name} へ入れ、失敗した後でまた入れることのある形は変換できません。失敗したときに使った番号の数を表せないためです。");
        }

        static int End(TSqlFragment part)=>part.StartOffset+part.FragmentLength;
    }
    // 最後に採番した値を読むか。
    private sealed class LastNumbers:TSqlFragmentVisitor{
        private bool found;
        internal static bool In(TSqlFragment fragment){
            var visitor=new LastNumbers();
            fragment.Accept(visitor);
            return visitor.found;
        }
        public override void Visit(FunctionCall node)=>this.found|=Same(node.FunctionName.Value,"SCOPE_IDENTITY");
        public override void Visit(GlobalVariableExpression node)=>this.found|=Same(node.Name,"@@IDENTITY");
    }
    private sealed class NumberedWrites(string name):TSqlFragmentVisitor{
        internal List<int> Found{get;}=[];
        public override void Visit(InsertSpecification node){if(Same(WorkName(node.Target),name)){this.Found.Add(node.StartOffset);}}
        public override void Visit(MergeSpecification node){if(Same(WorkName(node.Target),name)&&node.ActionClauses.Any(static clause=>clause.Action is InsertMergeAction)){this.Found.Add(node.StartOffset);}}
    }
    private sealed class Before<T>(int offset):TSqlFragmentVisitor where T:TSqlFragment{
        private bool found;
        internal static bool In(TSqlFragment whole,TSqlFragment at){
            var visitor=new Before<T>(at.StartOffset);
            whole.Accept(visitor);
            return visitor.found;
        }
        public override void Visit(TSqlFragment node)=>this.found|=node is T&&node.StartOffset<offset;
    }
    private static void CheckWritable(WorkColumn column,TSqlFragment at){
        if(column.Problem is{} problem){throw Unsupported(at,problem);}
    }
    // 表に入る前に、列の型の値にする。文字と2進は、長すぎればエラーになるので、ここでは切らない。
    private BoundExpression Stored(BoundExpression value,CatalogColumn column,TSqlFragment at){
        if(SqlTypeRules.IsNull(value.Type)||SqlTypeRules.IsString(value.Type)&&SqlTypeRules.IsString(column.Type)||SqlTypeRules.IsBinary(value.Type)&&SqlTypeRules.IsBinary(column.Type)){return value;}
        return this.binder.Convert(value,column.Type,at);
    }
    private BoundExpression Constant(WorkColumn column,TSqlFragment at)=>
        this.Stored(this.binder.BindScalar(column.Default??new NullLiteral(),this.scope,aggregateAllowed:false),column.Column,at);

    // 作業表の行は、式の中と同じ型で値を持つ。
    private string WorkValue(BoundExpression value)=>SqlTypeRules.IsNull(value.Type)?"null":this.emitter.ScalarValue(value);

    private string InsertWork(InsertSpecification insert){
        var work=this.FindWork(WorkName(insert.Target)!,insert);
        foreach(var column in work.Columns){CheckWritable(column,insert);}
        if(work.Columns.Any(static column=>column.Number is not null)){
            foreach(var block in this.tries){this.CheckNumbersAfterFailure(block,WorkName(insert.Target)!,insert);}
        }
        var written=insert.Columns.Select(column=>Column(work.Relation,column,column)).ToArray();
        if(written.Distinct().Count()!=written.Length){throw Unsupported(insert,"同じ列へ2回書く INSERT です。");}
        if(insert.InsertSource is ValuesInsertSource{IsDefaultValues:true}){
            var defaults=work.Columns.Where(static column=>column.Default is not null).ToArray();
            CatalogColumn[] set=[..defaults.Select(static column=>column.Column)];
            return Text(set,$"[new({RowArguments(work,set,[..defaults.Select(column=>this.WorkValue(this.Constant(column,insert)))])})]");
        }
        // 列を書かなければ、番号の列を除いた全部の列へ、順に入れる。
        var columns=insert.Columns.Count==0?[..work.Columns.Where(static column=>column.Number is null).Select(static column=>column.Column)]:written;
        // 書かない列のうち、既定値のある列。
        var missing=work.Columns.Where(column=>column.Default is not null&&!columns.Contains(column.Column)).ToArray();
        var fallback=missing.Select(column=>this.Constant(column,insert)).ToArray();
        CatalogColumn[] all=[..columns,..missing.Select(static column=>column.Column)];
        switch(insert.InsertSource){
            case ValuesInsertSource values:{
                this.CheckRecursion(values);
                var bound=values.RowValues.Select(row=>{
                    if(row.ColumnValues.Count!=columns.Length){throw Unsupported(row,"INSERT の列と値の数が違います。");}
                    return row.ColumnValues.Select((value,item)=>value is DefaultLiteral?this.Constant(work.Columns.First(column=>column.Column==columns[item]),value)
                        :this.binder.BindScalar(value,this.scope,aggregateAllowed:false)).ToArray();
                }).ToArray();
                if(bound.Length>1){
                    for(var item=0;item<columns.Length;item++){
                        var type=bound.Aggregate(SqlTypeRules.Null,(current,row)=>SqlTypeRules.Common(current,row[item].Type));
                        foreach(var row in bound){row[item]=this.binder.Convert(row[item],type,values);}
                    }
                }
                return Text(all,"["+string.Join(",",bound.Select((row,line)=>"new("+RowArguments(work,all,
                    [..row.Select((value,item)=>this.Stored(value,columns[item],values.RowValues[line].ColumnValues[item])).Concat(fallback).Select(this.WorkValue)])+")"))+"]");
            }
            case SelectInsertSource{Select:{} query}:
                return Text(all,this.WorkRows(query,items=>items.Count==columns.Length?(work,all):throw Unsupported(query,"INSERT の列と値の数が違います。"),fallback));
            default:throw Unsupported(insert,"この INSERT は、まだ変換できません。");
        }

        string Text(IEnumerable<CatalogColumn> columns,string rows)=>InsertText(work,columns,rows);
    }
    private static string InsertText(WorkTable work,IEnumerable<CatalogColumn> columns,string rows)=>
        $"{work.Local}.Insert([{string.Join(",",columns.Select(static column=>CSharpNames.String(column.Name)))}],{rows})";
    /// <summary>問い合わせの行を、列の型に合わせた作業表の行にする。target は、問い合わせの列を見て、入れる表と書く列を決める。</summary>
    private string WorkRows(QueryExpression query,Func<IReadOnlyList<BoundSelectItem>,(WorkTable Work,IReadOnlyList<CatalogColumn> Written)> target,IReadOnlyList<BoundExpression> fallback){
        var ordered=query.OrderByClause is not null||query is QuerySpecification{TopRowFilter:not null};
        var (bound,order,count,top)=ordered?this.binder.BindProcedureResult(query):(this.binder.Unify(this.binder.BindQuery(query,null),false),[],0,null);
        if(!ordered){count=bound.Items.Count;}
        var (work,written)=target([..bound.Items.Take(count)]);
        IEnumerable<BoundExpression> Values(IReadOnlyList<BoundExpression> items)=>items.Take(count).Select((item,index)=>this.Stored(item,written[index],query)).Concat(fallback);
        string Row(IReadOnlyList<string> values)=>$"new {work.Relation.RowType}({RowArguments(work,written,values)})";
        if(!ordered){return this.Rows(bound,Values,Row);}
        // 並べ替えと件数は、結果の列の形で書き、並んだ後で作業表の行にする。
        var keys=order.Select(static key=>key.Column).Distinct().ToArray();
        IEnumerable<BoundExpression> Sorted(IReadOnlyList<BoundExpression> items)=>Values(items).Concat(keys.Select(key=>items[key]));
        var shown=written.Count;
        (string,SqlTypeDescriptor Type)[] sorted=[..Sorted([..bound.Items.Select(static item=>item.Expression)]).Select(static item=>("",item.Type))];
        var rows=this.ResultSetOf(sorted,this.Rows(bound,Sorted),[..order.Select(key=>(shown+Array.IndexOf(keys,key.Column),key.Descending))],shown,top);
        var row=this.emitter.Variable("row");
        return $"global::System.Linq.Enumerable.Select({rows}.Rows,{row}=>{Row([..Enumerable.Range(0,shown).Select(index=>ResultValue(row,index,shown,sorted[index].Type))])})";
    }
    // 表の変数と一時表のほかの表か、関数を読むか。
    private sealed class ReadsTables:TSqlFragmentVisitor{
        private bool found;
        internal static bool In(TSqlFragment fragment){
            var visitor=new ReadsTables();
            fragment.Accept(visitor);
            return visitor.found;
        }
        public override void Visit(NamedTableReference node)=>this.found|=!IsWorkTable(node);
        public override void Visit(FunctionCall node)=>this.found|=node.CallTarget is not null;
        public override void Visit(SchemaObjectFunctionTableReference node)=>this.found=true;
    }
    private string UpdateWork(UpdateSpecification update){
        if(update.OutputIntoClause is{} into){throw Unsupported(into,"表の変数や一時表の UPDATE の OUTPUT は、まだ変換できません。");}
        var (target,where,joined)=this.WorkWrite(update);
        var work=this.FindWork(WorkName(target)!,update);
        this.CheckRecursion(update);
        var columns=new List<CatalogColumn>();
        var values=new List<ScalarExpression>();
        foreach(var clause in update.SetClauses){
            if(clause is not AssignmentSetClause{Column:{} column,Variable:null} assignment){throw Unsupported(clause,"表の変数や一時表の UPDATE の中で、変数へ代入する形は、まだ変換できません。");}
            var written=work.Columns.First(item=>item.Column==Column(work.Relation,column,clause));
            CheckWritable(written,clause);
            if(written.Number is not null){throw Unsupported(clause,$"番号を自動で付ける列 {written.Column.Name} は UPDATE で変えられません (本物ではエラー 8102)。");}
            if(columns.Contains(written.Column)){throw Unsupported(clause,"同じ列へ2回代入する UPDATE です。");}
            columns.Add(written.Column);
            values.Add(joined is not null?joined[values.Count].Value:assignment.NewValue is DefaultLiteral?written.Default??new NullLiteral():Compound(column,assignment.AssignmentKind,assignment.NewValue,clause));
        }
        var bound=this.BindTarget(target,where,values);
        for(var index=0;index<columns.Count;index++){
            var value=bound.Items[index].Expression;
            if(joined is not null&&!ReferenceEquals(joined[index].Value,joined[index].Original)&&value is BoundScalarSubquery{Query:var rows}){
                // 相手の行を読む値は、副問い合わせの中で列の型へ変換する。変換した後の値が同じなら、相手の行が2つ以上でもよい。
                rows.SelectItems[0]=rows.Items[0] with{Expression=this.Stored(rows.Items[0].Expression,columns[index],joined[index].Original)};
                value=new BoundScalarSubquery(rows,rows.Items[0].Expression.Type);
            }else{value=this.Stored(value,columns[index],values[index]);}
            bound.SelectItems[index]=bound.Items[index] with{Expression=value};
        }
        var (row,predicate,codes)=this.emitter.TargetRow(bound,internalValues:true);
        return $"{work.Local}.UpdateWhere({row}=>{predicate},{row}=>{row} with{{{string.Join(",",columns.Select((column,index)=>
            $"{column.CSharpName}={(SqlTypeRules.IsNull(bound.Items[index].Expression.Type)?"null":codes[index])}"))}}})";
    }
    private string DeleteWork(DeleteSpecification delete){
        var (target,where,_)=this.WorkWrite(delete);
        var work=this.FindWork(WorkName(target)!,delete);
        this.CheckRecursion(delete);
        var (row,predicate,_)=this.emitter.TargetRow(this.BindTarget(target,where,[]));
        return $"{work.Local}.DeleteWhere({row}=>{predicate})";
    }

    // SELECT … INTO #t。列の型は式から、NULL を許すかは、そのまま選んだ列だけから決まる。
    private void SelectInto(SelectStatement select,SchemaObjectName into){
        var name=into.BaseIdentifier.Value;
        if(!name.StartsWith('#')){throw Unsupported(select,"SELECT … INTO で、一時表ではない表を作る形は変換できません。必要なら、スキーマの変更として別に行ってください。");}
        if(select.ComputeClauses.Count!=0||select.On is not null){throw Unsupported(select,"この SELECT は変換できません。");}
        this.CheckTemporary(name,select);
        this.CheckRecursion(select);
        this.WriteWorkTable(new NamedTableReference{SchemaObject=into},()=>{
            WorkTable? created=null;
            var rows=this.WorkRows(select.QueryExpression,items=>{
                created=Create(items);
                return(created,created.Relation.Columns);
            },[]);
            return InsertText(created!,created!.Relation.Columns,rows);
        });

        WorkTable Create(IReadOnlyList<BoundSelectItem> items){
            var single=select.QueryExpression is QuerySpecification{FromClause.TableReferences:[NamedTableReference],UniqueRowFilter:not UniqueRowFilter.Distinct,GroupByClause:null};
            var inherits=false;
            var columns=items.Select((item,index)=>{
                if(item.Name.Length==0){throw Unsupported(select,$"SELECT … INTO の {index+1} 番目の列に名前がありません。");}
                var type=SqlTypeRules.IsNull(item.Expression.Type)?SqlTypeRules.Int:item.Expression.Type;
                if(type.Name is "xml" or "sql_variant" or "hierarchyid" or "geometry" or "geography" or "text" or "ntext" or "image" or "timestamp" or "rowversion"){
                    throw Unsupported(select,$"SELECT … INTO で型 {type.Name} の列 {item.Name} を作る形は、まだ変換できません。");
                }
                var column=item.Expression as BoundColumn;
                var plain=column is not null&&!column.Row.Nullable&&select.QueryExpression is QuerySpecification;
                var nullable=!plain||column!.Column.IsNullable;
                var numbered=plain&&single&&(column!.Row.Relation.IsWorkTable
                    ?this.works.TryGetValue(column.Row.Relation.Name,out var source)&&source.Columns.Any(known=>known.Column==column.Column&&known.Number is not null)
                    :this.database!.IsNumbered(column.Row.Relation,column.Column.Name));
                inherits|=numbered;
                var problem=!plain?$"SELECT … INTO で作った {name} の列 {item.Name} が NULL を許すかを決められないため、後から書く形は変換できません。先に CREATE TABLE で作ってください。"
                    :numbered
                        ?$"SELECT … INTO で作った {name} の列 {item.Name} は、番号を自動で付ける列になるため、後から書く形は変換できません。":null;
                return new WorkColumn(new(item.Name,item.Name,type,nullable),null,problem);
            }).ToArray();
            var work=this.AddWork(name,columns,[],this.current,select);
            if(inherits&&LastNumbers.In(this.procedure)){
                throw Unsupported(select,$"SELECT … INTO で番号の列を受け継ぐ {name} を作り、SCOPE_IDENTITY() か @@IDENTITY を読む形は変換できません。");
            }
            this.Line(this.WorkDeclaration(name,work,[]));
            return work;
        }
    }
}
