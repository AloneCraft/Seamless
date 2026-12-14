namespace Seamless.Management.Server;

internal static class RelationalSampleDatabase{
    internal const string Id="seamless-relational-samples";
    internal const string Name="RELサンプル";
    private const string EntryType=Name+".Database";
    private const string LegacyEntryType="RelationalSample.Shop";
    private const string PreviousSampleHash="C4B6D85BA451F0B830F2334AA0CBB5662A30BD4255F78363021B3BDE546C0F5E";
    private const string PreviousLayoutRelHash="6B5A60F85E90458A7B942EEFA1648219D1D922A754976C78B62904431214868C";
    private const string PreviousLayoutCSharpHash="A7E0210CB45A6F7E21967E4F538D6A417BA1DBE8C3858835248B058AEC322FB6";
    private const string SourcePath=Name+".cs";

    internal static void CheckDeletion(string id){
        if(id==Id){throw new ManagementException("Permission","RELサンプル DB は通常の削除操作では削除できません。");}
    }

    private sealed record SampleQuery(string Caption,string Member,int? Argument=null);

    private static readonly SampleQuery[] Queries=[
        new("選択と射影","在庫切れ商品"),
        new("引数付き関数","顧客の注文",1),
        new("列追加と列除去","在庫金額一覧"),
        new("自然結合とグループ集約","商品別売上"),
        new("列改名と条件付き結合","明細と商品名"),
        new("半結合","注文のある顧客"),
        new("反結合","注文の無い顧客"),
        new("和集合","東京か注文あり"),
        new("共通部分","東京で注文あり"),
        new("差集合","東京で注文なし"),
        new("商","全商品を買った顧客"),
        new("空集合を除数とする商","高い在庫の商品を全部買った顧客"),
        new("キーなし集約","明細の集計"),
        new("空の入力の集約","大口明細の集計"),
        new("行数","明細の件数"),
        new("重複を除いた行数","商品の種類"),
        new("再帰","含まれる部品"),
        new("直積","直積"),
        new("最小値・最大値・平均","明細の統計"),
        new("スカラー演算子","税込価格一覧"),
        new("顧客別注文件数","顧客別注文件数")
    ];

    internal static int Install(ManagementStore store,ManagementService service,UserAccount owner,bool update=false){
        var database=new Definition(Id,Name,DefinitionKind.Database,EntryType,"",new("v1",[
            new(SourcePath,ReadSource(SourcePath)),new("見本.rel",ReadSource("見本.rel"))
        ],[]));
        var id="db:"+Id;
        if(update&&store.Read<DefinitionVersion>("active",Id) is{} legacy&&
            (legacy.Definition.EntryType==LegacyEntryType||HasSourceHash(legacy.Definition.Source.Files,"見本.rel",PreviousSampleHash)||
                HasSourceHash(legacy.Definition.Source.Files,"見本.rel",PreviousLayoutRelHash))){
            var previous=legacy.Definition;
            var recompiled=HasSourceHash(previous.Source.Files,"見本.rel",PreviousSampleHash)||legacy.Database=="関係代数サンプル"
                ?WithCurrentSyntax(previous):previous;
            var queries=legacy.Database switch{
                "関係代数サンプル" when legacy.Definition.EntryType==LegacyEntryType=>ReadLegacyQueries(legacy),
                Name=>ReadTypedQueries(legacy with{Definition=recompiled}),
                _=>throw new ManagementException("Conflict","旧RELサンプルの名前が変更されています。")
            };
            service.PublishRelationalSampleUpgrade(owner,legacy,database,queries,recompiled);
        }
        CheckPublished(database);
        if(store.Read<DefinitionVersion>("active",Id) is not null){
            var current=service.Objects(owner,new(id)).Items.ToDictionary(item=>item.Id,StringComparer.Ordinal);
            for(var index=0;index<Queries.Length;index++){CheckPublished(Query(index,"global::"+current[Queries[index].Member].RecordType.Replace('+','.')));}
        }
        Publish(database);
        var catalog=service.Objects(owner,new(id)).Items.ToDictionary(item=>item.Id,StringComparer.Ordinal);
        for(var index=0;index<Queries.Length;index++){Publish(Query(index,"global::"+catalog[Queries[index].Member].RecordType.Replace('+','.')));}
        return Queries.Length;

        static string QueryId(int index)=>$"rel-sample-{index+1:00}-{Queries[index].Caption}";
        static Definition Query(int index,string rowType){
            var (_,member,argument)=Queries[index];
            var access=argument is int parameter?member+"("+parameter.ToString(global::System.Globalization.CultureInfo.InvariantCulture)+")":member;
            var entry=member+"のクエリ";
            var declaration=entry;
            if(argument is not null){declaration+="()";}
            var source=$$"""
                namespace {{Name}};
                public static partial class SampleQuery{
                    extension(global::{{EntryType}}.IReader q){
                        public global::Seamless.Collections.ISet<{{rowType}}> {{declaration}}=>q.{{access}};
                    }
                }
                """;
            return new Definition(QueryId(index),Name,DefinitionKind.Query,Name+".SampleQuery",entry,
                new("v1",[new("Query.cs",source)],[]));
        }

        static string CurrentType(string old)=>old.Replace(LegacyEntryType,EntryType,StringComparison.Ordinal)
            .Replace("RelationalSample.",Name+".",StringComparison.Ordinal);
        static string LegacyType(string current)=>current.Replace(EntryType,LegacyEntryType,StringComparison.Ordinal)
            .Replace(Name+".","RelationalSample.",StringComparison.Ordinal);
        // 通常の構文解析には旧文法を持ち込まない。既知の見本を検証し、移行元の再コンパイルだけに使う。
        static Definition WithCurrentSyntax(Definition original)=>original with{Source=original.Source with{
            Files=original.Source.Files.Select(file=>file.Path=="見本.rel"?file with{
                Text=file.Text.Replace("顧客の注文(顧客ID: int) =","顧客の注文(int 顧客ID)",StringComparison.Ordinal)
                    .Replace("where 顧客ID == @顧客ID","where 注文.顧客ID == 顧客ID",StringComparison.Ordinal)
            }:file).ToArray()
        }};
        Definition[] ReadTypedQueries(DefinitionVersion legacy){
            var oldType=legacy.Definition.EntryType==LegacyEntryType;
            var expected=oldType?database with{EntryType=LegacyEntryType,Source=database.Source with{
                Files=database.Source.Files.Select(file=>file.Path==SourcePath
                    ?new SourceFile("Schema.cs",file.Text.Replace(Name,"RelationalSample",StringComparison.Ordinal)
                        .Replace("class Database(","class Shop(",StringComparison.Ordinal)):file).ToArray()
            }}:database;
            var files=legacy.Definition.Source.Files;
            if(!oldType&&files.Length==2&&HasSourceHash(files,SourcePath,PreviousLayoutCSharpHash)&&HasSourceHash(files,"見本.rel",PreviousLayoutRelHash)){
                expected=expected with{Source=expected.Source with{Files=files}};
            }
            ValidateKnown(legacy,expected);
            var catalog=service.Objects(owner,new(id)).Items.ToDictionary(item=>item.Id,StringComparer.Ordinal);
            return Enumerable.Range(0,Queries.Length).Select(index=>{
                var query=Query(index,CurrentType("global::"+catalog[Queries[index].Member].RecordType.Replace('+','.')));
                var published=store.Read<DefinitionVersion>("active",query.Id)
                    ??throw new ManagementException("Conflict","旧クエリがありません: "+query.Id);
                if(!oldType){
                    ValidateKnown(published,query);
                    return query;
                }
                var source=query.Source with{Files=query.Source.Files.Select(file=>file with{
                    Text=LegacyType(file.Text).Replace("namespace "+Name+";","namespace RelationalSample;",StringComparison.Ordinal)
                }).ToArray()};
                ValidateKnown(published,query with{EntryType="RelationalSample.SampleQuery",Source=source});
                return query;
            }).ToArray();
        }
        static void ValidateKnown(DefinitionVersion published,Definition expected){
            if(published.Database!=expected.Database||(published.Definition with{Source=expected.Source}).Hash()!=expected.Hash()||
                !SameSource(published.Definition.Source,expected.Source)){
                throw new ManagementException("Conflict","登録済みの旧定義が更新対象と一致しません: "+expected.Id);
            }
        }
        Definition[] ReadLegacyQueries(DefinitionVersion legacy){
            var definition=legacy.Definition;
            var files=definition.Source.Files;
            if(definition.Kind!=DefinitionKind.Database||definition.EntryType!=LegacyEntryType||definition.Migration is not null||
                definition.Source.References.Length!=0||files.Length!=2||
                !HasSourceHash(files,"Schema.cs","5D7AA22FFFF6C7D04F78337B248993FF502EFA2F0D48F0F774DB94A3208A87DC")||
                !HasSourceHash(files,"見本.rel","5A56790973F68F6B843A5DF81A7CD8CD9888D502E4237B3804BCB1A7436950C0")){
                throw new ManagementException("Conflict","登録済みの内容が更新対象の旧RELサンプルと一致しません。");
            }
            var sources=new string[20];
            for(var index=0;index<sources.Length;index++){
                var queryId=QueryId(index);
                var published=store.Read<DefinitionVersion>("active",queryId);
                if(published is null||published.Database!=legacy.Database||published.Definition is not{
                    Kind:DefinitionKind.Query,WritesData:false,EntryType:"RelationalSample.SampleQuery",EntryMember:"Run",
                    Source:{Files:[{Path:"Query.cs",Text:var source}],References:[]}}){
                    throw new ManagementException("Conflict","更新対象の旧クエリと一致しません: "+queryId);
                }
                sources[index]=source.ReplaceLineEndings("\n");
            }
            if(Hash(string.Join("\n",sources))!="669A84F2CC2ECFABA097A26D40712FF7BCAA47B005ED14643695755ED9F68DCB"||
                store.Read<DefinitionVersion>("active",QueryId(Queries.Length-1)) is not null){
                throw new ManagementException("Conflict","旧RELサンプルの登録クエリが変更されています。");
            }
            return sources.Select((source,index)=>{
                const string prefix="IEnumerable<";
                var start=source.IndexOf(prefix,StringComparison.Ordinal)+prefix.Length;
                var end=source.IndexOf('>',start);
                return Query(index,CurrentType(source[start..end]));
            }).ToArray();
        }
        static bool HasSourceHash(SourceFile[] files,string path,string hash)=>
            files.SingleOrDefault(file=>file.Path==path) is{} file&&Hash(file.Text.ReplaceLineEndings("\n"))==hash;
        static string Hash(string text)=>Convert.ToHexString(
            global::System.Security.Cryptography.SHA256.HashData(global::System.Text.Encoding.UTF8.GetBytes(text)));
        bool CheckPublished(Definition definition){
            if(store.Read<DefinitionVersion>("active",definition.Id) is not{} existing){return false;}
            if(existing.Database==definition.Database&&existing.Definition.EntryMember==definition.EntryMember&&
                (existing.Definition with{Source=definition.Source}).Hash()==definition.Hash()&&SameSource(existing.Definition.Source,definition.Source)){return true;}
            throw new ManagementException("Conflict","既存の定義を確認してください。RELサンプルを再生成するには現行の定義が必要です: "+definition.Id);
        }
        void Publish(Definition definition){
            if(CheckPublished(definition)){return;}
            var draft=service.FindDraft(owner,definition.Id);
            if(draft is not null&&(draft.BaseVersion!=0||draft.DatabaseChange is{Delete:true}||
                (draft.Definition with{Source=definition.Source}).Hash()!=definition.Hash()||!SameSource(draft.Definition.Source,definition.Source))){
                throw new ManagementException("Conflict","既存の下書きを上書きできません: "+definition.Id);
            }
            draft??=service.SaveDraft(owner,new(definition,0,0,0){DatabaseChange=definition.Kind==DefinitionKind.Database?new(null):null});
            Apply(draft);
        }
        void Apply(Draft draft){
            var id=draft.Definition.Id;
            var preview=service.Preview(owner,new(id,draft.Revision));
            if(!preview.CanApply){throw new ManagementException("Validation",string.Join(Environment.NewLine,preview.Diagnostics.Select(item=>item.Message)));}
            var result=service.Apply(owner,new(id,draft.Revision,preview.Token,Guid.NewGuid()){BundleHash=preview.BundleHash});
            if(result.State!=OperationState.Succeeded){throw new ManagementException("Apply",id+" "+result.Error);}
        }
    }

    private static bool SameSource(SourceSnapshot left,SourceSnapshot right){
        static SourceSnapshot Normalize(SourceSnapshot source)=>source with{
            Files=source.Files.Select(file=>file with{Text=file.Text.ReplaceLineEndings("\n")}).ToArray()
        };
        return Normalize(left).Hash()==Normalize(right).Hash();
    }

    private static string ReadSource(string file){
        using var stream=typeof(RelationalSampleDatabase).Assembly.GetManifestResourceStream("Seamless.Management.RelationalSample."+file)
            ??throw new InvalidOperationException("サンプルのソースがありません: "+file);
        using var reader=new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
