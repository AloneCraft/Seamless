namespace Seamless.Database.SqlTranslation;
/// <summary>SQL の型。名前は小文字の SQL Server の型名(nvarchar・decimal など)。長さ -1 は max。</summary>
public sealed record SqlTypeDescriptor(string Name,int? Length=null,byte? Precision=null,byte? Scale=null,string? Collation=null){
    /// <summary>型名から作る。別名の型(sysname など)は元の型へ直す。</summary>
    public static SqlTypeDescriptor Of(string name,int? length=null,byte? precision=null,byte? scale=null,string? collation=null){
        var lower=name.ToLowerInvariant();
        if(lower=="sysname"){
            return new("nvarchar",128,null,null,collation);
        }
        if(lower=="numeric"){
            lower="decimal";
        }
        return new(lower,length,precision,scale,collation);
    }
    /// <inheritdoc/>
    public override string ToString(){
        if(this.Length is not null&&(SqlTypeRules.IsString(this)||SqlTypeRules.IsBinary(this))){
            if(this.Length==-1){
                return this.Name+"(max)";
            }
            return $"{this.Name}({this.Length})";
        }
        if(this.Name=="decimal"){
            return $"decimal({this.Precision},{this.Scale})";
        }
        return this.Name;
    }
}
/// <summary>表またはビューの列。</summary>
/// <param name="Name">SQL 上の列名。</param>
/// <param name="CSharpName">生成された行の型のプロパティ名。</param>
/// <param name="Type">SQL の型。</param>
/// <param name="IsNullable">NULL を許すか。生成された行のプロパティの型(int か int? か)を決める。</param>
public sealed record CatalogColumn(string Name,string CSharpName,SqlTypeDescriptor Type,bool IsNullable){
    /// <summary>番号が自動で付く列か。列を書かない INSERT は、この列を飛ばす。</summary>
    internal bool IsIdentity{get;init;}
    /// <summary>ほかの列から計算する列か。列を書かない INSERT は、この列を飛ばす。</summary>
    internal bool IsComputed{get;init;}
    internal bool IsTypedSqlServerValue{get;init;}
    internal bool IsXmlValue{get;init;}
}
/// <summary>FROM に書ける表またはビュー。</summary>
/// <param name="Schema">SQL 上のスキーマ名。</param>
/// <param name="Name">SQL 上の名前。</param>
/// <param name="Access">読み取りの入口 q からたどる式(q を除く。例: <c>Database.Sales.Customer</c>)。</param>
/// <param name="RowType">行の型の完全な名前(global:: から)。</param>
/// <param name="Columns">列。</param>
/// <param name="IsView">ビューのとき true。</param>
public sealed record CatalogRelation(string Schema,string Name,string Access,string RowType,IReadOnlyList<CatalogColumn> Columns,bool IsView=false){
    /// <summary>列の値が式の中の C# の型のままか(派生表・PIVOT の行のタプル)。false なら生成された行の型(int・DateOnly など)から変換して読む。</summary>
    public bool InternalValues{get;init;}
    /// <summary>手続きの中だけの表(表変数か一時表)か。</summary>
    internal bool IsWorkTable{get;init;}
    internal bool HasSystemVersioning{get;init;}
    internal bool HasTriggers{get;init;}
    internal (string Column,string KeyType)? IntegralPrimaryKey{get;init;}
    /// <summary>主キーの列の SQL 上の名前。主キーが無いか、分からなければ空。</summary>
    internal IReadOnlyList<string> PrimaryKey{get;init;}=[];
    /// <summary>手続きの中だけの表の、同じ値の行が2つ無いと決めてある列の組。NULL どうしも同じ値とみなす。</summary>
    internal IReadOnlyList<IReadOnlyList<string>> WorkKeys{get;init;}=[];
}
/// <summary>
/// 翻訳に使う目録。表とビューの列と型、生成されるコンテナの名前を持つ。
/// 取込の生成器が、自分の付けた C# の名前で作って渡す。
/// </summary>
public sealed class TranslationCatalog{
    private readonly Dictionary<(string Schema,string Name),CatalogRelation> relations=new(SchemaNameComparer.Instance);
    /// <param name="rootNamespace">生成されるコードのルートの名前空間。</param>
    /// <param name="containerType">コンテナの型の完全な名前(global:: から)。スキーマ別の読み取り口は DB 名前空間内の <c>スキーマ.IReader</c>。</param>
    /// <param name="databaseCollation">データベースの既定の照合順序。リテラルの文字列と CHAR() に使う。</param>
    /// <param name="relations">表とビュー。</param>
    public TranslationCatalog(string rootNamespace,string containerType,string databaseCollation,IEnumerable<CatalogRelation> relations){
        this.RootNamespace=rootNamespace;
        this.ContainerType=containerType;
        this.DatabaseCollation=databaseCollation;
        foreach(var relation in relations){
            this.relations[(relation.Schema,relation.Name)]=relation;
        }
    }
    /// <summary>ルートの名前空間。</summary>
    public string RootNamespace{get;}
    internal TextRuleSource TextRules=>TextRuleSource.For(this.RootNamespace,this.DatabaseCollation);
    /// <summary>コンテナの型。</summary>
    public string ContainerType{get;}
    /// <summary>データベースの既定の照合順序。</summary>
    public string DatabaseCollation{get;}
    /// <summary>一時表の文字の列が、COLLATE を書かないときに使う照合順序。分からなければ null。</summary>
    internal string? TemporaryCollation{get;init;}
    /// <summary>表の形の引数と表変数に使う、表の型。</summary>
    internal IReadOnlyList<Rdbms.SqlTableTypeDefinition> TableTypes{get;init;}=[];
    /// <summary>元の型に別の名前を付けた型 (CREATE TYPE … FROM)。</summary>
    internal IReadOnlyList<Rdbms.SqlAliasType> AliasTypes{get;init;}=[];
    /// <summary>別の名前を付けた型なら、その型。スキーマを書かない名前が2つ以上あるときは、どれか決まらない。</summary>
    internal Rdbms.SqlAliasType? AliasType(Microsoft.SqlServer.TransactSql.ScriptDom.UserDataTypeReference reference,out bool ambiguous){
        ambiguous=false;
        if(reference.Name is not{BaseIdentifier.Value:var name,DatabaseIdentifier:null,ServerIdentifier:null} written||reference.Parameters.Count!=0){return null;}
        var found=this.AliasTypes.Where(type=>type.Name.Equals(name,StringComparison.OrdinalIgnoreCase)
            &&(written.SchemaIdentifier is not{Value:var schema}||type.Schema.Equals(schema,StringComparison.OrdinalIgnoreCase))).ToArray();
        ambiguous=found.Length>1;
        return ambiguous?null:found.FirstOrDefault();
    }
    /// <summary>スキーマごとの、手続きと行の型を置くクラス。</summary>
    internal IReadOnlyDictionary<string,ProcedureClass> ProcedureClasses{get;init;}=new Dictionary<string,ProcedureClass>();
    /// <summary>decimal(38,19) を桁の決まりの無い数とみなし、掛け算の途中で小数の桁を減らさず、C# の decimal で計算するか。</summary>
    internal bool KeepsDecimals{get;set;}
    /// <summary>スキーマを書かない名前を探すときのスキーマ。</summary>
    public string DefaultSchema{get;init;}="dbo";
    internal IReadOnlyList<CatalogScalarRoutine> ScalarRoutines{get;init;}=[];
    /// <summary>表かビューを探す。大文字小文字は区別しない(SQL Server の既定と同じ)。</summary>
    public CatalogRelation? Find(string schema,string name){
        this.relations.TryGetValue((schema,name),out var relation);
        return relation;
    }
    /// <summary>
    /// 取込の生成器が付けたスキーマの C# の名前(SQL 上の名前から)。生成器は名前が重なると付け替えるので、
    /// 生成器と組むときはこれを渡す。無いスキーマは <see cref="CSharpNames.Identifier"/> の規則で付ける。
    /// </summary>
    public IReadOnlyDictionary<string,string>? SchemaIdentifiers{get;init;}
    /// <summary>スキーマの C# の名前。</summary>
    public string SchemaIdentifier(string schema){
        if(this.SchemaIdentifiers is not null){
            foreach(var pair in this.SchemaIdentifiers){
                if(string.Equals(pair.Key,schema,StringComparison.OrdinalIgnoreCase)){
                    return pair.Value;
                }
            }
        }
        return CSharpNames.Identifier(schema);
    }
    internal bool UseNamespaceReaders{get;init;}
    /// <summary>スキーマの読み取りの入口の型(拡張ブロックの受け手)。</summary>
    public string ReaderType(string schema)=>$"global::{this.RootNamespace}.{this.SchemaIdentifier(schema)}.IReader";
    private sealed class SchemaNameComparer:IEqualityComparer<(string Schema,string Name)>{
        public static SchemaNameComparer Instance{get;}=new();
        public bool Equals((string Schema,string Name) x,(string Schema,string Name) y)=>string.Equals(x.Schema,y.Schema,StringComparison.OrdinalIgnoreCase)&&string.Equals(x.Name,y.Name,StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string Schema,string Name) value)=>HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(value.Schema),StringComparer.OrdinalIgnoreCase.GetHashCode(value.Name));
    }
}

internal sealed record CatalogScalarRoutine(string Schema,string Name,string Access,SqlTypeDescriptor[] Parameters,SqlTypeDescriptor ReturnType);

/// <summary>1つのスキーマの手続きを置くクラス。</summary>
/// <param name="Path">名前空間から書いた、クラスの名前。</param>
/// <param name="Members">もう使っている名前。行の型の名前は、これを避けて付ける。</param>
internal sealed record ProcedureClass(string Path,HashSet<string> Members){
    /// <summary>このスキーマの表の型ごとに作った、行の型の名前。1つの表の型に1つだけ作る。</summary>
    internal Dictionary<string,string> TypeRows{get;}=new(StringComparer.Ordinal);
}
