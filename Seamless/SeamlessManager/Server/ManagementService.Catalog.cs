namespace Seamless.Management.Server;

public sealed partial class ManagementService{
    public const string SystemDatabaseId="system";
    public CatalogPage<CatalogDatabase> Databases(UserAccount user,long cursor=0,string versionToken=""){
        lock(this.store.Gate){
            user=this.CurrentActor(user);
            var token=this.CatalogToken(versionToken);if(cursor<0){throw new ManagementException("InvalidRequest","ページ指定が不正です。");}
            var hostHashes=new Dictionary<string,string>(StringComparer.Ordinal);
            var page=this.store.SelectPage<DefinitionVersion,CatalogDatabase>("active",cursor,100,
                item=>item.Definition.Kind==DefinitionKind.Database&&!this.store.IsDisplacedPlacement(item)&&Can(user,item.Database,ManagementPermission.View)&&ManagementPlacement.HasDatabaseEntry(this.store.Root,item),
                item=>{
                    var availability=this.runtime.DescribeAvailability(item,hostHashes);
                    return new("db:"+item.Definition.Id,item.Database,item.Definition.Id,item.Version,item.ArtifactHash,false){
                        HasRelationalSource=item.Definition.Source.Files.Any(file=>SourceEditor.IsRelationalPath(file.Path)),
                        DeletionProtected=item.Definition.Id==RelationalSampleDatabase.Id,
                        PlacementError=availability.Placement,HostCompatibilityError=availability.Host,DeletionPending=this.store.HasDeletionMarker(item.Database),
                        CanManageCalibrationSettings=Can(user,item.Database,ManagementPermission.Manage)
                    };
                });
            var items=page.Items;
            if(!page.HasMore&&Can(user,"*",ManagementPermission.Manage)){
                items=[..items,..this.store.UnregisteredPlacements.Select(item=>new CatalogDatabase(
                    "placement:"+item.Name,item.Name,"",item.Version,"",false){PlacementError=item.Error})];
            }
            if(cursor==0&&Can(user,"*",ManagementPermission.Manage)){items=[new(SystemDatabaseId,"system","",0,"",true),..items];}
            return new(items,page.NextCursor,page.HasMore,token);
        }
    }
    public CatalogPage<CatalogSchema> Schemas(UserAccount user,CatalogRequest request)=>this.CatalogRead(user,request,(type,items)=>Slice(NativeCatalog.Schemas(type).Concat(items.Select(item=>item.Details.Object.Schema)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(name=>new CatalogSchema(name)),request.Cursor,this.CatalogToken(request.VersionToken)));
    public CatalogPage<DefinitionSummary> Queries(UserAccount user,CatalogRequest request){
        lock(this.store.Gate){
            user=this.CurrentActor(user);
            var database=this.CatalogVersion(user,request.DatabaseId)??throw new ManagementException("InvalidRequest","利用者DBを指定してください。");
            var token=this.CatalogToken(request.VersionToken);
            if(request.Cursor<0){throw new ManagementException("InvalidRequest","ページ指定が不正です。");}
            var page=this.store.SelectPage<DefinitionVersion,DefinitionSummary>("active",request.Cursor,100,
                item=>item.Definition.Kind==DefinitionKind.Query&&string.Equals(this.store.CurrentDatabase(item.Definition),database.Database,StringComparison.OrdinalIgnoreCase),
                item=>new(new(item.Definition.Id,database.Database,item.Definition.Kind,item.Definition.EntryType,item.Definition.EntryMember,item.Definition.WritesData),item.Version,item.Owner,item.CreatedAt,item.ArtifactHash));
            return new(page.Items,page.NextCursor,page.HasMore,token);
        }
    }
    public CatalogPage<CatalogObject> Objects(UserAccount user,CatalogRequest request)=>this.CatalogRead(user,request,(_,items)=>Slice(items.Select(item=>item.Details.Object.Kind switch{"ScalarFunction" or "TableFunction"=>item.Details.Object with{Parameters=item.Details.Parameters,ReturnType=item.Details.Object.ReturnType??item.Details.ReturnType},"StoredProcedure"=>item.Details.Object with{Parameters=item.Details.Parameters,ReturnType=item.Details.ReturnType},_=>item.Details.Object}).Where(item=>(request.IncludeSystemObjects||item.Kind is not ("SystemTable" or "SystemView" or "SystemProperty"))&&(request.Schema is null||item.Schema==request.Schema)&&(request.Kind is null||item.Kind==request.Kind)&&(string.IsNullOrEmpty(request.NameFilter)||item.Name.Contains(request.NameFilter,StringComparison.OrdinalIgnoreCase))),request.Cursor,this.CatalogToken(request.VersionToken)));
    public CatalogObjectDetails ObjectDetails(UserAccount user,CatalogRequest request)=>this.CatalogRead(user,request,(_,items)=>items.FirstOrDefault(item=>item.Details.Object.Id==(request.DatabaseId==SystemDatabaseId?request.ObjectId:DatabaseSystemObjects.CanonicalId(request.ObjectId)))?.Details??throw new ManagementException("NotFound","オブジェクトがありません。"));
    public CatalogObjectDetails PublishedObjectDetails(UserAccount user,CatalogRequest request){var details=this.ObjectDetails(user,request);return details with{ViewSource=null,Source=details.Source with{Path=null,Start=0,Length=0,Available=false,UnavailableReason="PublishedMetadata"}};}
    public CatalogObjectSource ObjectSource(UserAccount user,CatalogRequest request){
        lock(this.store.Gate){
            user=this.CurrentActor(user);
            if(this.CatalogVersion(user,request.DatabaseId) is{} visible){RequireSource(user,visible);}
        }
        var details=this.ObjectDetails(user,request);
        lock(this.store.Gate){
            user=this.CurrentActor(user);
            var version=this.CatalogVersion(user,request.DatabaseId);
            if(version is not null){RequireSource(user,version);}
            if(!details.Source.Available){return new(details.Source,null);}
            if(version is null||version.Version!=details.Source.Version||version.ArtifactHash!=details.Source.ArtifactHash){
                throw new ManagementException("CatalogChanged","対象の公開定義が変わりました。");
            }
            return new(details.Source,version);
        }
    }
    private string CatalogToken(string expected){var token=this.store.InstanceId.ToString("N")+":"+this.store.CatalogRevision;if(expected.Length>0&&expected!=token){throw new ManagementException("CatalogChanged","一覧取得後に公開定義または権限が変わりました。一覧を更新してください。");}return token;}
    private DefinitionVersion? CatalogVersion(UserAccount user,string id){
        if(id==SystemDatabaseId){Require(user,"*",ManagementPermission.Manage);return null;}
        if(!id.StartsWith("db:",StringComparison.Ordinal)){throw new ManagementException("InvalidRequest","DB識別情報が不正です。");}
        var version=this.store.Read<DefinitionVersion>("active",id[3..])??throw new ManagementException("NotFound","稼働DBがありません。");Require(user,version.Database,ManagementPermission.View);
        if(version.Definition.Kind!=DefinitionKind.Database){throw new ManagementException("InvalidRequest","DB定義ではありません。");}return version;
    }
    private T CatalogRead<T>(UserAccount user,CatalogRequest request,Func<Type,IEnumerable<NativeCatalog.Item>,T> read,bool includeRuntimeTables=true){
        DefinitionVersion version;
        CompiledSource compiled;
        lock(this.store.Gate){
            user=this.CurrentActor(user);_=this.CatalogToken(request.VersionToken);
            if(this.CatalogVersion(user,request.DatabaseId) is not{} basis){
                return read(this.store.SystemCatalogType,NativeCatalog.Read(this.store.SystemCatalogType,null).Concat(SystemViews()));
            }
            version=basis;
            compiled=this.runtime.ReadArtifact(version);
        }
        using var image=compiled;
        var context=new ManagedLoadContext(imported:compiled.ImportedBuild);
        try{
            using var stream=new MemoryStream(compiled.AssemblyBytes);
            var type=context.LoadFromStream(stream).GetType(version.Definition.EntryType,true)!;
            var includesRuntimeTables=request.ObjectId is{} id?NativeRuntime.IsRuntimeTable(id):request.Kind is null or "Table";
            var dynamicItems=includeRuntimeTables&&includesRuntimeTables&&typeof(global::Seamless.Database.Query.RuntimeSqlDatabaseContainer).IsAssignableFrom(type)
                ?this.runtime.ReadRuntimeTableCatalog(version):[];
            lock(this.store.Gate){
                user=this.CurrentActor(user);
                _=this.CatalogToken(request.VersionToken);
                var actual=this.CatalogVersion(user,request.DatabaseId);
                if(actual is null||actual.Version!=version.Version||actual.ArtifactHash!=version.ArtifactHash){
                    throw new ManagementException("CatalogChanged","対象の公開定義が変わりました。");
                }
                var items=NativeCatalog.Read(type,version,procedures:true).Where(item=>!DatabaseSystemObjects.Contains(item.Details.Object.Id))
                    .Concat(dynamicItems).Concat(DatabaseMetadata(user,version));
                if(!Can(user,version.Database,ManagementPermission.Edit)){
                    items=items.Select(static item=>item with{Details=item.Details with{
                        Source=item.Details.Source with{Path=null,Start=0,Length=0,Available=false,UnavailableReason="Permission"},
                        ViewSource=null
                    }});
                }
                return read(type,items);
            }
        }finally{context.Unload();}
    }
    internal static CatalogPage<T> Slice<T>(IEnumerable<T> source,long cursor,string token){
        if(cursor<0||cursor>int.MaxValue){throw new ManagementException("InvalidRequest","ページ指定が不正です。");}
        const int pageSize=100;
        var items=source.Skip((int)cursor).Take(pageSize+1).ToArray();
        if(items.Length<=pageSize){return new(items,cursor+items.Length,false,token);}
        return new(items[..pageSize],cursor+pageSize,true,token);
    }
}
