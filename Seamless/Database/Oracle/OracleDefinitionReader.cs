using Seamless.Database.Rdbms;

namespace Seamless.Database.Oracle;

/// <param name="Definition">問い合わせ。読む権限が無ければ null。</param>
/// <param name="Object">利用者が作った型の行を返すか。</param>
/// <param name="Filtered">利用者によって見える行が変わる決まりがあるか。</param>
internal sealed record OracleViewRow(string Name,string? Definition,bool Object,bool Filtered);

/// <summary>
/// ビューの定義を、同じ結果になる T-SQL へ直して、目録に入れる形にする。
/// 直せない物は、理由を知らせて外す。外した物を使う物も、外す。
/// </summary>
/// <param name="table">取り込む表。取り込まない表は null。</param>
/// <param name="columns">ビューの列。利用者が作った型があれば null。</param>
/// <param name="names">表とビューの全部の名前。</param>
internal sealed class OracleDefinitionReader(string owner,Func<string,OracleRelation?> table,Func<string,(string Name,OracleColumnType Type)[]?> columns,IEnumerable<OracleViewRow> views,
    IEnumerable<string> names,Action<CompatibilityObjectKind,string,string,string> issue){
    private readonly Dictionary<string,OracleViewRow> views=views.ToDictionary(static view=>view.Name,StringComparer.Ordinal);
    private readonly ILookup<string,string> names=names.ToLookup(static name=>name,StringComparer.OrdinalIgnoreCase);
    // 値が null の物は、取り込めない。作っている途中の物も null にしておく。
    private readonly Dictionary<string,(OracleRelation Relation,ViewCatalog Catalog)?> done=new(StringComparer.Ordinal);

    internal ViewCatalog[] Views()=>[..this.views.Keys.Order(StringComparer.Ordinal).Select(name=>this.View(name)?.Catalog).OfType<ViewCatalog>()];
    private (OracleRelation Relation,ViewCatalog Catalog)? View(string name){
        if(this.done.TryGetValue(name,out var made)){return made;}
        if(!this.views.TryGetValue(name,out var row)){return null;}
        this.done.Add(name,null);
        try{
            if(this.names[name].Count()>1){throw new NotSupportedException("大文字と小文字だけが違う名前の表かビューが、ほかにあります。");}
            if(row.Object){throw new NotSupportedException("利用者が作った型の行を返します。");}
            if(row.Filtered){throw new NotSupportedException("利用者によって見える行が変わる決まりが付いています。");}
            if(string.IsNullOrWhiteSpace(row.Definition)){throw new NotSupportedException("定義を読む権限がありません。");}
            var types=columns(name)??throw new NotSupportedException("利用者が作った型の列があります。");
            if(types.GroupBy(static column=>column.Name,StringComparer.OrdinalIgnoreCase).FirstOrDefault(static group=>group.Count()>1) is{Key:{} same}){throw new NotSupportedException($"大文字と小文字だけが違う名前の列 {same} があります。");}
            var reader=new OracleReader(new(owner,name=>table(name)??this.View(name)?.Relation));
            var definition=reader.View(row.Definition,types);
            var catalog=new ViewCatalog(name,[..types.Select(static (column,index)=>new ColumnCatalog(index,column.Name,Type(column.Type),false))],null,$"CREATE VIEW [dbo].{OracleReader.Quote(name)} AS {definition}");
            foreach(var (code,text) in reader.Notes){issue(CompatibilityObjectKind.View,name,code,text);}
            return this.done[name]=(new(name,[..types.Select(static column=>new OracleColumn(column.Name,column.Type,true,false))],true),catalog);
        }catch(NotSupportedException error){
            issue(CompatibilityObjectKind.View,name,"VIEW","このビューは取り込みません。"+error.Message);
            return null;
        }
    }
    private static DatabaseType Type(OracleColumnType type)=>OracleTypes.Map(type,true,out var reason,out _)??throw new NotSupportedException($"型 {type}: {reason}");
}
