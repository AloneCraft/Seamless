using System.Globalization;
using Seamless.Database.Compilation;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;
using Seamless.Database.SqlTranslation;
using Seamless.Database.Transfer;

namespace Seamless.Database.MySql;

/// <summary>表を作る文。順番は「Tables → 行を入れる → ForeignKeys」。</summary>
/// <param name="Differences">作れるが、動きが変わる所。</param>
internal sealed record MySqlSchemaScript(IReadOnlyList<string> Tables,IReadOnlyList<string> ForeignKeys,IReadOnlyList<CompatibilityIssue> Differences){
    // InnoDB の、索引1つのキーの長さと列の数、行の長さの上限。
    private const int maximumKeyBytes=3072;
    private const int maximumKeyParts=16;
    private const int maximumRowBytes=65535;
    // 長さの決まっていない列を、検索のための索引に入れるときの文字数。
    private const int prefixLength=255;
    // この製品が足す、一意の索引の名前。
    private const string uniquePrefix="seamless__unique_";

    /// <summary>目録の表を、MySQL の文にする。同じ動きにできない表は、理由を failures に入れて続ける。</summary>
    internal static MySqlSchemaScript Create(DatabaseCatalog catalog,NativeTypeSource types,ICollection<ExportFailure> failures){
        var writer=new MySqlWriter(types);
        var (tables,keys,differences)=(new List<string>(),new List<string>(),new List<CompatibilityIssue>());
        var relations=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        // 外部キーと CHECK の名前は、DB の中で1つだけ。
        var constraints=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var schema in catalog.Schemas){
            foreach(var table in schema.Tables){
                var owner=schema.Name+"."+table.Name;
                var count=failures.Count;
                Try(()=>{
                    if(!relations.TryAdd(writer.Relation(schema.Name,table.Name),owner)){
                        throw new NotSupportedException("MySQL の名前が、"+relations[writer.Relation(schema.Name,table.Name)]+" と同じになります。");
                    }
                });
                var builder=new Table(writer,types,catalog,schema.Name,table,constraints,differences);
                builder.Write(Try);
                if(failures.Count==count){
                    tables.Add(builder.Sql());
                    keys.AddRange(builder.ForeignKeys);
                }

                void Try(Action action){
                    try{action();}catch(NotSupportedException error){failures.Add(new(owner,error.Message));}
                }
            }
        }
        foreach(var sequence in catalog.ImportedSqlSequences??[]){
            differences.Add(new(CompatibilityObjectKind.Constraint,sequence.Schema,sequence.Name,null,"SEQUENCE","番号を作るシーケンスは、MySQL に無いため作りません。",[]));
        }
        foreach(var trigger in catalog.ImportedSqlDatabaseTriggers??[]){
            differences.Add(new(CompatibilityObjectKind.Trigger,"",trigger.Name,null,"DATABASE_TRIGGER","DB トリガーは、MySQL に無いため作りません。",[]));
        }
        return new(tables,keys,differences);
    }

    /// <summary>手続きの中だけの表を作る文。キーの決まりは、普通の表と同じにする。</summary>
    /// <param name="names">MySQL での名前。2つ目からは、同じ文でもう一度読むための写しで、列だけを持つ。</param>
    /// <param name="checks">行の検査の条件。</param>
    internal static IEnumerable<string> WorkTable(MySqlWriter writer,NativeTypeSource types,NativeProcedureWorkTable table,IReadOnlyList<string> names,IReadOnlyList<string> checks){
        ColumnCatalog[] columns=[..table.Columns.Select(static (column,index)=>new ColumnCatalog(index,column.Name,new DatabaseType(DatabaseTypeKind.Int32,column.IsNullable),false))];
        var primary=table.Keys.FirstOrDefault(key=>key.Columns.All(name=>!columns.Single(column=>column.Name==name).Type.IsNullable));
        var builder=new Table(writer,types,new("",[]),"",new(table.Name,columns,primary is null?null:new("",[..primary.Columns.Select(static name=>new KeyColumnCatalog(name,false))]),
            uniqueKeys:[..table.Keys.Where(key=>key!=primary).Select(static key=>new UniqueKeyCatalog("",[..key.Columns.Select(static name=>new KeyColumnCatalog(name,false))]){IsSystemNamed=true})]),[],[]);
        builder.Write(static action=>action());
        return names.Select((name,index)=>builder.Temporary(name,index==0?checks:null));
    }

    /// <summary>列の型。時刻だけの型は、式には使えないが、列には置ける。</summary>
    internal static string ColumnType(SqlTypeDescriptor type)=>type.Name=="time"?string.Create(CultureInfo.InvariantCulture,$"time({Math.Min(type.Scale??7,(byte)6)})"):MySqlWriter.Type(type);

    // 1つの表の文を組み立てる。
    private sealed class Table(MySqlWriter writer,NativeTypeSource types,DatabaseCatalog catalog,string schema,TableCatalog table,HashSet<string> constraints,List<CompatibilityIssue> differences){
        private readonly List<string> parts=[];
        private readonly HashSet<string> indexNames=new(StringComparer.OrdinalIgnoreCase){"PRIMARY"};
        private readonly HashSet<string> firstColumns=new(StringComparer.Ordinal);
        private readonly string[] columns=[..table.Columns.Select(static column=>column.Name)];
        private string options="";
        private int strict;
        internal List<string> ForeignKeys{get;}=[];
        internal string Sql()=>"CREATE TABLE "+writer.Relation(schema,table.Name)+" (\n    "+string.Join(",\n    ",this.parts)+"\n) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARACTER SET utf8mb4"+this.options;

        /// <summary>手続きの中だけの表にする。checks が null なら、列だけを作る。</summary>
        internal string Temporary(string name,IReadOnlyList<string>? checks)=>"CREATE TEMPORARY TABLE "+name+" ("+string.Join(",",checks is null?this.parts.Take(this.columns.Length):this.parts.Concat(checks.Select(static check=>"CHECK ("+check+")")))
            +") ENGINE=InnoDB DEFAULT CHARACTER SET utf8mb4;";

        internal void Write(Action<Action> attempt){
            attempt(()=>{
                if(table.TemporalPeriod is not null){throw new NotSupportedException("変更の履歴を自動で残す表は、MySQL にはありません。");}
                if(table.MemoryOptimized is not null){throw new NotSupportedException("メモリ最適化表は、まだ MySQL の形で書けません。");}
                if(catalog.ImportedSqlColumnEncryption?.Columns.Any(column=>column.Schema==schema&&column.Table==table.Name)==true){throw new NotSupportedException("暗号化した列は、MySQL へそのまま移せません。");}
                if(this.columns.GroupBy(static name=>name,StringComparer.OrdinalIgnoreCase).FirstOrDefault(static group=>group.Count()>1) is{} same){
                    throw new NotSupportedException("大文字と小文字だけが違う列の名前は、MySQL では使えません。 "+string.Join(", ",same));
                }
            });
            foreach(var column in table.Columns){attempt(()=>this.Column(column));}
            attempt(this.RowSize);
            if(table.PrimaryKey is{} primary){attempt(()=>this.Unique("PRIMARY KEY",primary.Columns));}
            foreach(var key in table.UniqueKeys){attempt(()=>this.Unique(this.Index("UNIQUE KEY",key.Name,key.IsSystemNamed),key.Columns));}
            foreach(var index in table.SecondaryIndexes){attempt(()=>this.Ordinary(index.Name,[new(index.Column,false)]));}
            foreach(var index in table.AdditionalIndexes??[]){attempt(()=>this.Additional(index));}
            attempt(this.Identity);
            foreach(var check in table.CheckConstraints){attempt(()=>this.Check(check));}
            foreach(var key in table.ForeignKeys){attempt(()=>this.ForeignKey(key));}
        }

        private SqlTypeDescriptor TypeOf(string column)=>types.Column(schema,table.Name,column)??throw new NotSupportedException("列 "+column+" の SQL の型が分かりません。");
        private ColumnCatalog Find(string name)=>table.Columns.FirstOrDefault(column=>column.Name==name)??throw new InvalidDataException($"表 {schema}.{table.Name} に列 {name} がありません。");
        private static NotSupportedException Refused(string item,string reason)=>new(item+" — "+reason);

        private void Column(ColumnCatalog column){
            try{
                var type=this.TypeOf(column.Name);
                var text=writer.Quote(column.Name)+" "+ColumnType(type);
                if(column.ComputedDefinition is not null){
                    var expression=column.ComputedExpression??throw new NotSupportedException("計算列の式を読み取れません。 "+column.ComputedDefinition);
                    this.RefuseIdentity(expression);
                    text+=" GENERATED ALWAYS AS ("+writer.Computed(schema,table.Name,this.columns,expression,type)+") "+(column.IsComputedPersisted?"STORED":"VIRTUAL");
                    differences.AddRange(writer.Notes(CompatibilityObjectKind.Column,schema,table.Name,column.Name).Where(static note=>note.Code!="MYSQL_TIME_OFFSET"));
                }
                if(!column.Type.IsNullable){text+=" NOT NULL";}
                if(column.IsIdentity){text+=" AUTO_INCREMENT";}
                // 書けない既定値は、既定値だけを外して知らせる。
                if(writer.DefaultProblem(schema,table,column) is{} problem){
                    differences.Add(new(CompatibilityObjectKind.Column,schema,table.Name,column.Name,"MYSQL_DEFAULT",$"既定値を書き出しません。この列に値を書かないで行を足すと、"
                        +(column.Type.IsNullable?"NULL が入ります。":"エラーになります(strict でない sql_mode では、0 や空の文字が入ります)。")+$"元の値: {column.DefaultDefinition}。理由: {problem}",[]));
                }else if(column.DefaultDefinition is not null&&writer.Default(schema,table.Name,column,type) is{} value){text+=" DEFAULT ("+value+")";}
                if(type.Name=="datetimeoffset"){
                    differences.Add(new(CompatibilityObjectKind.Column,schema,table.Name,column.Name,"MYSQL_TIME_OFFSET","時差の付いた日時は、世界標準時の日時にして入れます。元の時差は消えます。"
                        +"たとえば「2026-01-01 08:00 +09:00」は「2025-12-31 23:00」になります。値を足すときと読むときも、世界標準時として扱ってください。",[]));
                }
                this.parts.Add(text);
            }catch(NotSupportedException error){throw Refused("列 "+column.Name,error.Message);}
        }
        // 長さの決まっていない列は、行の外に置かれるので、行の中では少ししか使わない。
        private void RowSize(){
            var size=this.columns.Sum(name=>types.Column(schema,table.Name,name) is{} type?Bytes(type) is{} bytes?(long)bytes+3:12:0);
            if(size>maximumRowBytes){throw new NotSupportedException(string.Create(CultureInfo.InvariantCulture,$"MySQL の1行の列の長さの合計は {maximumRowBytes} バイトまでです。文字は1つ4バイトと数えて {size} バイトになります。"));}
        }
        // その型の値の、いちばん長いバイト数。長さが決まっていなければ null。
        private static int? Bytes(SqlTypeDescriptor type)=>type.Name switch{
            _ when SqlTypeRules.IsString(type)=>type.Length>0?type.Length*4:null,
            "binary" or "varbinary"=>type.Length>0?type.Length:null,
            "image"=>null,
            "uniqueidentifier"=>16,
            "decimal"=>30,
            _=>9
        };

        // ---- 索引 ----
        private string Index(string kind,string name,bool systemNamed)=>systemNamed||name.Length>64||name.StartsWith(MySqlSupport.Prefix,StringComparison.OrdinalIgnoreCase)||!this.indexNames.Add(name)?kind:kind+" "+writer.Quote(name);
        private string Constraint(string name,bool systemNamed)=>systemNamed||name.Length>64||!constraints.Add(name)?"":"CONSTRAINT "+writer.Quote(name)+" ";
        private string Keys(IEnumerable<KeyColumnCatalog> keys)=>string.Join(",",keys.Select(key=>writer.Quote(key.Name)+(key.IsDescending?" DESC":"")));

        /// <summary>主キーと一意の決まり。MySQL の決まりの方が緩いときは、SQL Server と同じ行を断る索引を足す。</summary>
        private void Unique(string head,IReadOnlyList<KeyColumnCatalog> keys){
            var size=0;
            var (needed,expressions)=(false,new List<string>());
            foreach(var key in keys){
                var type=this.TypeOf(key.Name);
                if(type.Name=="varbinary"){throw new NotSupportedException("長さの変わるバイト列 "+key.Name+" は、後ろの 0 の扱いが SQL Server と違うため、キーにできません。");}
                size+=Bytes(type)??throw new NotSupportedException("長さの決まっていない列 "+key.Name+" は、MySQL ではキーにできません。");
                var name=writer.Quote(key.Name);
                // 後ろの空白だけが違う値を、SQL Server は同じと見なす。char(n) は、読むと空白が消えるので、もう同じになる。
                var trims=this.IgnoresOnlyThere(type);
                var value=trims?"RTRIM("+name+")":name;
                if(this.Find(key.Name).Type.IsNullable){
                    // SQL Server は、NULL も1つの値と数える。MySQL は、NULL の行を何個でも入れる。
                    expressions.Add("(IFNULL("+(type.Name=="bit"?name+"+0":value)+","+Smallest(type)+"))");
                    expressions.Add("("+name+" IS NULL)");
                    needed=true;
                }else{
                    expressions.Add(trims?"("+value+")":name);
                    needed|=trims;
                }
            }
            if(size>maximumKeyBytes){throw new NotSupportedException(string.Create(CultureInfo.InvariantCulture,$"MySQL のキーの長さは {maximumKeyBytes} バイトまでです。文字は1つ4バイトと数えて {size} バイトになります。 {string.Join(", ",keys.Select(static key=>key.Name))}"));}
            if(expressions.Count>maximumKeyParts){throw new NotSupportedException("NULL を許す列が多い一意の決まりは、MySQL の索引の列の数の上限を超えます。");}
            this.parts.Add(head+" ("+this.Keys(keys)+")");
            foreach(var name in keys.Select(static key=>key.Name)){
                if(this.TypeOf(name) is var text&&SqlTypeRules.IsString(text)&&MySqlSupport.KeyDifference(text.Collation??types.DefaultCollation) is{} difference
                    &&!differences.Any(item=>(item.Schema,item.Name,item.Column,item.Code)==(schema,table.Name,name,"MYSQL_TEXT_KEY"))){
                    differences.Add(new(CompatibilityObjectKind.Column,schema,table.Name,name,"MYSQL_TEXT_KEY","値の重なりを断る文字の列です。文字の比べ方が、MySQL と少し違います。"+difference,[]));
                }
            }
            this.firstColumns.Add(keys[0].Name);
            if(needed){this.parts.Add("UNIQUE KEY "+writer.Quote(uniquePrefix+(++this.strict).ToString(CultureInfo.InvariantCulture))+" ("+string.Join(",",expressions)+")");}
        }
        // SQL Server では後ろの空白の違いを無視し、MySQL の列の決まりでは無視しない型か。
        private bool IgnoresOnlyThere(SqlTypeDescriptor type)=>type.Name is "varchar" or "nvarchar"&&SqlCollation.Get(type.Collation??types.DefaultCollation).IgnoresTrailingSpaces
            &&ColumnType(type).Contains(" COLLATE utf8mb4_",StringComparison.Ordinal)&&ColumnType(type).Contains("_0900_",StringComparison.Ordinal);
        // NULL の代わりに比べる値。NULL かどうかは、隣の列で見分ける。
        private static string Smallest(SqlTypeDescriptor type)=>type.Name switch{
            _ when SqlTypeRules.IsString(type)=>"_utf8mb4''",
            "binary" or "varbinary" or "uniqueidentifier"=>"X''",
            "real" or "float"=>"0E0",
            "date"=>"DATE'1000-01-01'",
            "datetime" or "datetime2" or "smalldatetime" or "datetimeoffset"=>"TIMESTAMP'1000-01-01 00:00:00'",
            "time"=>"TIME'00:00:00'",
            _=>"0"
        };
        // 検索のための索引は、答えを変えない。長すぎる列は、先頭だけを入れる。
        private void Ordinary(string name,IReadOnlyList<KeyColumnCatalog> keys){
            var room=maximumKeyBytes/keys.Count;
            var items=keys.Select(key=>{
                var type=this.TypeOf(key.Name);
                var size=Bytes(type);
                var prefix=size is null||size>room&&(SqlTypeRules.IsString(type)||SqlTypeRules.IsBinary(type))
                    ?"("+Math.Min(prefixLength,room/4).ToString(CultureInfo.InvariantCulture)+")":"";
                return writer.Quote(key.Name)+prefix+(key.IsDescending?" DESC":"");
            }).ToArray();
            this.parts.Add(this.Index("KEY",name,false)+" ("+string.Join(",",items)+")");
            if(!items[0].Contains('(',StringComparison.Ordinal)){this.firstColumns.Add(keys[0].Name);}
        }
        private void Additional(SqlAdditionalIndex index){
            try{
                if(index.Definition is not{} definition){throw new NotSupportedException("索引の内容を読み取れません。 "+index.UnsupportedReason);}
                if(definition.IsUnique){
                    if(definition.Options.IgnoreDuplicateKeys){throw new NotSupportedException("重なる行を黙って捨てる索引は、MySQL にはありません。");}
                    this.Unique(this.Index("UNIQUE KEY",index.Name,false),definition.Keys);
                }else if(definition.Kind is SqlAdditionalIndexKind.Clustered or SqlAdditionalIndexKind.Nonclustered&&definition.Keys.Length is>0 and<=maximumKeyParts){
                    this.Ordinary(index.Name,definition.Keys);
                }
                // ほかの索引(列ごとの格納、XML)は、速さのためだけの物なので作らない。
            }catch(NotSupportedException error){throw Refused("索引 "+index.Name,error.Message);}
        }

        // ---- 番号を自動で付ける列 ----
        private void Identity(){
            if(table.Columns.FirstOrDefault(static column=>column.IsIdentity) is not{} column){return;}
            var type=this.TypeOf(column.Name);
            if(!SqlTypeRules.IsInteger(type)){throw Refused("列 "+column.Name,"整数でない番号の列は、MySQL にはありません。 "+type);}
            // 増える幅は、MySQL ではサーバーの設定で決まり、表ごとには決められない。
            if(column.IdentityIncrement!=1){throw Refused("列 "+column.Name,"1ずつ増えない番号の列は、MySQL では作れません。");}
            var next=column.InitialIdentityValue is{} last?last+1:column.IdentitySeed;
            if(next<1){throw Refused("列 "+column.Name,"0 以下から始まる番号の列は、MySQL では作れません。");}
            // もっと大きい番号の行を入れれば、次の番号も自動でその後ろになる。
            this.options=" AUTO_INCREMENT="+next.ToString("F0",CultureInfo.InvariantCulture);
            if(!this.firstColumns.Contains(column.Name)){this.parts.Add("KEY ("+writer.Quote(column.Name)+")");}
        }
        private void RefuseIdentity(SqlServer.SqlServerConstraintExpression expression){
            if(table.Columns.Any(column=>column.IsIdentity&&Mentions(expression,column.Name))){throw new NotSupportedException("番号の列を使う式は、MySQL では表に書けません。");}
        }
        private static bool Mentions(SqlServer.SqlServerConstraintExpression expression,string column)=>expression.Column==column
            ||new[]{expression.Left,expression.Right,expression.Alternative}.Concat(expression.Arguments??[]).Any(operand=>operand is not null&&Mentions(operand,column));

        // ---- 決まり ----
        private void Check(CheckConstraintCatalog check){
            try{
                var expression=check.Expression??throw new NotSupportedException("式を読み取れません。 "+check.Definition);
                this.RefuseIdentity(expression);
                if(table.ForeignKeys.Where(static key=>key.DeleteAction=="SET_NULL"||key.UpdateAction is "SET_NULL" or "CASCADE").SelectMany(static key=>key.Columns).FirstOrDefault(pair=>Mentions(expression,pair.Column)) is{Column:{} moved}){
                    throw new NotSupportedException("外部キーが自動で書き換える列 "+moved+" は、MySQL では CHECK に使えません。");
                }
                this.parts.Add(this.Constraint(check.Name,check.IsSystemNamed)+"CHECK ("+writer.Check(schema,table.Name,this.columns,expression,out var guarded)+")"+(check.IsDisabled?" NOT ENFORCED":""));
                var notes=writer.Notes(CompatibilityObjectKind.Constraint,schema,table.Name);
                if(!check.IsDisabled){differences.AddRange(notes.Where(note=>note.Code!="MYSQL_TIME_OFFSET"&&!differences.Contains(note)));}
                if(guarded&&!check.IsDisabled){this.Differ("CHECK_LIKE",$"CHECK {check.Name} は、LIKE で探す文字のすぐ後ろに、濁点などを別の文字で付けた値も断ります。");}
            }catch(NotSupportedException error){throw Refused("CHECK "+check.Name,error.Message);}
        }
        private void ForeignKey(ForeignKeyCatalog key){
            // 止めてある外部キーは、何も断らない。
            if(key.IsDisabled){
                this.Differ("DISABLED_FOREIGN_KEY",$"止めてある外部キー {key.Name} は、MySQL では止めて置けないため作りません。");
                return;
            }
            var parent=catalog.Schemas.FirstOrDefault(item=>item.Name==key.ReferencedSchema)?.Tables.FirstOrDefault(item=>item.Name==key.ReferencedTable)
                ??throw Refused("外部キー "+key.Name,$"参照先の表 {key.ReferencedSchema}.{key.ReferencedTable} がありません。");
            // 参照先のキーと同じ並びで書く。
            var target=new[]{parent.PrimaryKey?.Columns}.Concat(parent.UniqueKeys.Select(static item=>item.Columns)).Concat((parent.AdditionalIndexes??[]).Where(static item=>item.Definition?.IsUnique==true).Select(static item=>(IReadOnlyList<KeyColumnCatalog>)item.Definition!.Keys))
                .FirstOrDefault(columns=>columns is not null&&columns.Select(static item=>item.Name).ToHashSet(StringComparer.Ordinal).SetEquals(key.Columns.Select(static pair=>pair.ReferencedColumn)))
                ??throw Refused("外部キー "+key.Name,"参照先の列が、主キーでも一意のキーでもありません。");
            var pairs=target.Select(item=>key.Columns.First(pair=>pair.ReferencedColumn==item.Name)).ToArray();
            this.ForeignKeys.Add("ALTER TABLE "+writer.Relation(schema,table.Name)+" ADD "+this.Constraint(key.Name,key.IsSystemNamed)+"FOREIGN KEY ("+string.Join(",",pairs.Select(pair=>writer.Quote(pair.Column)))+") REFERENCES "
                +writer.Relation(key.ReferencedSchema,key.ReferencedTable)+" ("+string.Join(",",pairs.Select(pair=>writer.Quote(pair.ReferencedColumn)))+")"+Action("DELETE",key.DeleteAction)+Action("UPDATE",key.UpdateAction));
            if(pairs.Any(pair=>this.IgnoresOnlyThere(this.TypeOf(pair.Column)))){
                this.Differ("FOREIGN_KEY_SPACES",$"外部キー {key.Name} は、後ろの空白だけが参照先と違う行を断ります。SQL Server は断りません。");
            }
            if(key.ReferencedSchema==schema&&key.ReferencedTable==table.Name){
                this.Differ("SELF_REFERENCE",$"外部キー {key.Name} は、行を1つずつ確かめます。参照する行と参照される行を1つの文で消すと、消す順番によって断られます。");
            }

            string Action(string change,string action)=>action.Replace('_',' ') switch{
                "NO ACTION"=>"",
                "CASCADE" or "SET NULL"=>" ON "+change+" "+action.Replace('_',' '),
                var other=>throw Refused("外部キー "+key.Name,"参照先が変わったときの動き "+other+" は、MySQL では使えません。")
            };
        }
        private void Differ(string code,string text)=>differences.Add(new(CompatibilityObjectKind.Constraint,schema,table.Name,null,code,text,[]));
    }
}
